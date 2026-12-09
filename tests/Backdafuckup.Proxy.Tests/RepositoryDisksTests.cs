using Backdafuckup.Testing.Proxy;

namespace Backdafuckup.Proxy.Tests;

/// <summary>
/// Repository disks on a fake Linux proxy (spec 2026-11-24-1246, stage 2): which LUNs of the target qualify, what the
/// preparation runs and writes, and that a repository opens only while its disk is mounted.
/// </summary>
public sealed class RepositoryDisksTests : IDisposable
{
    private const string Target = "iqn.2000-01.com.example:nas01.default-target.0001";
    private const string OtherTarget = "iqn.2000-01.com.example:array01.snapshots";
    private const string Uuid = "7b1f0d2e-3c4a-4b5c-8d6e-9f0a1b2c3d4e";
    private const long Size = 4L << 20;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("bdfu-repository-disks-");
    private readonly FileBlockDevices _devices = new();
    private readonly List<string> _commands = [];

    public RepositoryDisksTests()
    {
        foreach (var directory in new[] { "sys/block", "sys/class/block", "proc/self", "dev/disk/by-uuid", "etc", "srv/backdafuckup", "luns" })
        {
            Directory.CreateDirectory(Path.Combine(_root.FullName, directory));
        }

        File.WriteAllText(MountInfo, "22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n");
        Lun("sdb", "6001405aa1b2c3d4e5f6a7b8c9d0e1f2");
        Lun("sdc", "6001405aa1b2c3d4e5f6a7b8c9d0e1f3"); // carries a file system
        Lun("sdd", "6001405aa1b2c3d4e5f6a7b8c9d0e1f4", firstByte: 0x42); // data at its start, no signature blkid knows
        Lun("sde", "6001405aa1b2c3d4e5f6a7b8c9d0e1f5");
        Directory.CreateDirectory(Path.Combine(_root.FullName, "sys/block/sde/sde1")); // partitioned
        Lun("sdf", "6001405aa1b2c3d4e5f6a7b8c9d0e1f6"); // the other target's
        _devices.RescanAsync(CancellationToken.None).Wait(); // the LUNs are there (the iSCSI login made them appear)
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string MountInfo => Path.Combine(_root.FullName, "proc/self/mountinfo");

    private string Dev => Path.Combine(_root.FullName, "dev");

    private string Etc => Path.Combine(_root.FullName, "etc");

    private string Registry => Path.Combine(Etc, "backdafuckup-proxy", "repository-disks.json");

    private string MountPath(string name) => Path.Combine(_root.FullName, "srv/backdafuckup", name);

    private static RepositoryDiskRequest Request(string name = "nas1", string serial = "6001405aa1b2c3d4e5f6a7b8c9d0e1f2", long size = Size) =>
        new(name, ["192.0.2.8"], Target, serial, size);

    public void Dispose() => _root.Delete(recursive: true);

    private void Lun(string name, string serial, byte firstByte = 0)
    {
        var file = Path.Combine(_root.FullName, "luns", name);
        var data = new byte[Size];
        data[0] = firstByte;
        File.WriteAllBytes(file, data);
        _devices.Attach(name, file, serial);
        Directory.CreateDirectory(Path.Combine(_root.FullName, "sys/block", name));
    }

    /// <summary>XFS shut down after I/O errors: statfs still answers, reading a directory does not.</summary>
    private bool _shutDown;

    private LinuxRepositoryDisks Disks() => new(
        _devices, RunAsync, Registry, Path.Combine(_root.FullName, "srv/backdafuckup"), Etc,
        Path.Combine(_root.FullName, "sys"), Path.Combine(_root.FullName, "proc"), Dev, connect: (_, _, _) => Task.CompletedTask,
        readDirectory: path =>
        {
            if (_shutDown)
            {
                throw new IOException("Input/output error");
            }
        });

    /// <summary>The machine's programs, answering from (and changing) the fake machine.</summary>
    private Task<(int, string)> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var line = $"{program} {string.Join(' ', arguments)}";
        _commands.Add(line);
        (int, string) result = (program, arguments.ToArray()) switch
        {
            ("iscsiadm", ["-m", "discovery", ..]) => (0, $"192.0.2.8:3260,1 {Target}\n"),
            ("iscsiadm", ["-m", "session", "-P", "3"]) => (0,
                $"iSCSI Transport Class version 2.0-870\nTarget: {Target} (non-flash)\n\tCurrent Portal: 192.0.2.8:3260,1\n\t\tAttached SCSI devices:\n" +
                "\t\tscsi3 Channel 00 Id 0 Lun: 1\n\t\t\tAttached scsi disk sdb\t\tState: running\n\t\t\tAttached scsi disk sdc\t\tState: running\n" +
                "\t\t\tAttached scsi disk sdd\t\tState: running\n\t\t\tAttached scsi disk sde\t\tState: running\n" +
                $"Target: {OtherTarget} (non-flash)\n\t\t\tAttached scsi disk sdf\t\tState: running\n"),
            ("iscsiadm", _) => (0, string.Empty),
            ("blkid", ["-p", "-o", "export", var path]) when path.EndsWith("/sdc", StringComparison.Ordinal) => (0, $"DEVNAME={path}\nUUID=0f0e\nTYPE=ext4\nUSAGE=filesystem\n"),
            ("blkid", ["-p", ..]) => (2, string.Empty),
            ("blkid", ["-s", "UUID", "-o", "value", _]) => (0, Uuid + "\n"),
            ("systemctl", ["cat", "open-iscsi.service"]) => (0, "[Unit]\n"),
            ("systemctl", ["cat", _]) => (1, "No files found"),
            ("systemctl", ["enable", "--now", _]) => Mount(),
            ("systemctl", ["disable", "--now", _]) => Unmount(),
            ("mkdir", ["-p", var directory]) => Created(directory),
            ("rmdir", [var directory]) => Removed(directory),
            _ => (0, string.Empty),
        };
        return Task.FromResult(result);
    }

    private (int, string) Removed(string directory)
    {
        Directory.Delete(directory);
        return (0, string.Empty);
    }

    /// <summary>systemd unmounts it: mountinfo no longer shows it.</summary>
    private (int, string) Unmount()
    {
        File.WriteAllLines(MountInfo, File.ReadAllLines(MountInfo).Where(l => !l.Contains(MountPath("nas1"), StringComparison.Ordinal)));
        return (0, string.Empty);
    }

    private (int, string) Created(string directory)
    {
        Directory.CreateDirectory(directory);
        return (0, string.Empty);
    }

    /// <summary>systemd mounts the new file system: mountinfo shows it, udev links its UUID.</summary>
    private (int, string) Mount()
    {
        var partition = Path.Combine(Dev, "sdb1");
        File.WriteAllBytes(partition, []);
        File.CreateSymbolicLink(Path.Combine(Dev, "disk/by-uuid", Uuid), "../../sdb1");
        Directory.CreateDirectory(Path.Combine(_root.FullName, "sys/class/block/sdb1"));
        File.WriteAllText(Path.Combine(_root.FullName, "sys/class/block/sdb1/dev"), "8:17\n");
        File.AppendAllText(MountInfo, $"98 22 8:17 / {MountPath("nas1")} rw,noatime shared:40 - xfs {partition} rw,attr2\n");
        return (0, string.Empty);
    }

    [Fact]
    public async Task The_scan_lists_only_the_targets_LUNs_and_says_why_one_cannot_be_used()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "LinuxRepositoryDisks runs on a Linux proxy; the fake root has its paths and unit names.");
        var candidates = await Disks().ScanAsync(["192.0.2.8"], Target, Ct);

        Assert.Equal(["sdb", "sdc", "sdd", "sde"], candidates.Select(c => c.Device));
        Assert.Null(candidates[0].Refusal);
        Assert.Equal("it carries a ext4 signature", candidates[1].Refusal);
        Assert.Equal("it is not blank: its first MiB holds data", candidates[2].Refusal);
        Assert.Equal("it has partitions", candidates[3].Refusal);
        Assert.Contains($"iscsiadm -m discovery -t sendtargets -p 192.0.2.8 -o new", _commands);
        Assert.Contains($"iscsiadm -m node -T {Target} -p 192.0.2.8 --login", _commands);

        // Only the iSCSI sessions are rescanned, never every SCSI host (a VM's IDE ports can block for minutes).
        Assert.Contains("iscsiadm -m session --rescan", _commands);
        Assert.Equal(1, _devices.Rescans);

        // The scan never changes how the target starts at boot.
        Assert.DoesNotContain(_commands, c => c.Contains("node.startup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dry_run_lists_every_command_and_file_and_changes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "LinuxRepositoryDisks runs on a Linux proxy; the fake root has its paths and unit names.");
        var result = await Disks().PrepareAsync(Request(), dryRun: true, Ct);

        Assert.True(result.Succeeded, string.Join('\n', result.Output));
        Assert.Null(result.Disk);
        Assert.Contains($"would run: iscsiadm -m node -T {Target} -p 192.0.2.8 -o update -n node.startup -v automatic", result.Output);
        Assert.Contains($"would run: parted -s -a optimal {Dev}/sdb mklabel gpt mkpart bdfu-nas1 xfs 1MiB 100%", result.Output);
        Assert.Contains($"would run: mkfs.xfs -q -K -L nas1 {Dev}/sdb1", result.Output);
        Assert.Contains($"would run: chattr +i {MountPath("nas1")}", result.Output);
        Assert.Contains($"would write {Etc}/systemd/system/{LinuxRepositoryDisks.MountUnit(MountPath("nas1"))}:", result.Output);
        Assert.Contains($"    ReadWritePaths=-{Path.Combine(_root.FullName, "srv/backdafuckup")}", result.Output);
        Assert.DoesNotContain(_commands, c => c.StartsWith("parted", StringComparison.Ordinal) || c.StartsWith("mkfs", StringComparison.Ordinal) || c.Contains("node.startup", StringComparison.Ordinal));
        Assert.False(File.Exists(Registry));
        Assert.False(Directory.Exists(Path.Combine(Etc, "systemd")));
    }

    [Fact]
    public async Task Preparing_partitions_formats_mounts_and_records_the_disk_and_a_repository_opens_on_it_only_while_mounted()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "LinuxRepositoryDisks runs on a Linux proxy; the fake root has its paths and unit names.");
        var disks = Disks();
        var result = await disks.PrepareAsync(Request(), dryRun: false, Ct);

        Assert.True(result.Succeeded, string.Join('\n', result.Output));
        Assert.NotNull(result.Disk);
        Assert.True(result.Disk.Mounted, result.Disk.Problem);
        Assert.Equal(MountPath("nas1"), result.Disk.MountPath);
        var unit = LinuxRepositoryDisks.MountUnit(MountPath("nas1"));
        var writes = _commands.Where(c => !c.StartsWith("iscsiadm -m discovery", StringComparison.Ordinal) && !c.StartsWith("iscsiadm -m node -T " + Target + " -p 192.0.2.8 --login", StringComparison.Ordinal)
                                          && !c.StartsWith("iscsiadm -m session", StringComparison.Ordinal) && !c.StartsWith("blkid -p", StringComparison.Ordinal)
                                          && !c.StartsWith("systemctl cat", StringComparison.Ordinal) && !c.StartsWith("udevadm", StringComparison.Ordinal)).ToList();
        Assert.Equal(
        [
            $"iscsiadm -m node -T {Target} -p 192.0.2.8 -o update -n node.startup -v automatic",
            $"iscsiadm -m node -T {Target} -p 192.0.2.8 -o update -n node.session.timeo.replacement_timeout -v 600",
            "systemctl enable open-iscsi.service",
            $"parted -s -a optimal {Dev}/sdb mklabel gpt mkpart bdfu-nas1 xfs 1MiB 100%",
            $"mkfs.xfs -q -K -L nas1 {Dev}/sdb1",
            $"blkid -s UUID -o value {Dev}/sdb1",
            $"mkdir -p {MountPath("nas1")}",
            $"chattr +i {MountPath("nas1")}",
            "systemctl daemon-reload",
            $"systemctl enable --now {unit}",
        ], writes);
        var mountUnit = File.ReadAllText(Path.Combine(Etc, "systemd/system", unit));
        Assert.Contains($"What=/dev/disk/by-uuid/{Uuid}", mountUnit, StringComparison.Ordinal);
        Assert.Contains($"Where={MountPath("nas1")}", mountUnit, StringComparison.Ordinal);
        Assert.Contains("Options=_netdev,noatime,nofail", mountUnit, StringComparison.Ordinal);
        Assert.Contains("After=network-online.target iscsid.service open-iscsi.service", mountUnit, StringComparison.Ordinal);
        var dropIn = File.ReadAllText(Path.Combine(Etc, "systemd/system/backdafuckup-proxy.service.d/repository-disk-nas1.conf"));
        Assert.Contains($"ReadWritePaths=-{Path.Combine(_root.FullName, "srv/backdafuckup")}\n", dropIn, StringComparison.Ordinal);
        Assert.Contains($"After={unit}", dropIn, StringComparison.Ordinal);

        // Recorded: listed, and the LUN is no candidate any more; the name and the LUN cannot be used twice.
        Assert.Equal("nas1", Assert.Single(disks.List()).Name);
        Assert.Equal("it is repository disk nas1 already (" + MountPath("nas1") + ")", (await disks.ScanAsync(["192.0.2.8"], Target, Ct))[0].Refusal);
        Assert.Contains("there is a repository disk named nas1 already", (await disks.PrepareAsync(Request(serial: "6001405aa1b2c3d4e5f6a7b8c9d0e1f5"), true, Ct)).Output[^1], StringComparison.Ordinal);
        Assert.Contains("is repository disk nas1 already", (await disks.PrepareAsync(Request(name: "nas2"), true, Ct)).Output[^1], StringComparison.Ordinal);

        // A repository on it opens while it is mounted, not when its empty mount point is all there is.
        Assert.Null(disks.PathRefusal(Path.Combine(MountPath("nas1"), "repo1")));
        Assert.Null(disks.PathRefusal(Path.Combine(_root.FullName, "elsewhere")));
        File.WriteAllText(MountInfo, "22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n");
        Assert.StartsWith($"repository disk nas1 ({MountPath("nas1")}): it is not mounted", disks.PathRefusal(Path.Combine(MountPath("nas1"), "repo1")), StringComparison.Ordinal);
        Assert.False(Assert.Single(disks.List()).Mounted);
    }

    [Fact]
    public async Task Removing_a_disk_unmounts_it_forgets_it_and_logs_out_of_its_target_and_leaves_its_data()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "LinuxRepositoryDisks runs on a Linux proxy; the fake root has its paths and unit names.");
        var disks = Disks();
        Assert.True((await disks.PrepareAsync(Request(), dryRun: false, Ct)).Succeeded);
        var unit = LinuxRepositoryDisks.MountUnit(MountPath("nas1"));
        var unitFile = Path.Combine(Etc, "systemd/system", unit);
        var dropIn = Path.Combine(Etc, "systemd/system/backdafuckup-proxy.service.d/repository-disk-nas1.conf");

        // The dry run lists every step and changes nothing.
        _commands.Clear();
        var dry = await disks.RemoveAsync("nas1", dryRun: true, Ct);
        Assert.True(dry.Succeeded, string.Join('\n', dry.Output));
        Assert.Contains($"would run: systemctl disable --now {unit}", dry.Output);
        Assert.Contains($"would remove {unitFile}", dry.Output);
        Assert.Contains($"would run: iscsiadm -m node -T {Target} -p 192.0.2.8 --logout", dry.Output);
        Assert.Empty(_commands);
        Assert.Single(disks.List());

        var removed = await disks.RemoveAsync("nas1", dryRun: false, Ct);
        Assert.True(removed.Succeeded, string.Join('\n', removed.Output));
        Assert.Equal(
        [
            $"systemctl disable --now {unit}",
            "systemctl daemon-reload",
            $"chattr -i {MountPath("nas1")}",
            $"rmdir {MountPath("nas1")}",
            $"iscsiadm -m node -T {Target} -p 192.0.2.8 -o update -n node.startup -v manual",
            $"iscsiadm -m node -T {Target} -p 192.0.2.8 --logout",
        ], _commands);
        Assert.False(File.Exists(unitFile));
        Assert.False(File.Exists(dropIn));
        Assert.False(Directory.Exists(MountPath("nas1")));
        Assert.Empty(disks.List());
        Assert.Equal("Repository disk nas1 is removed; LUN 6001405aa1b2c3d4e5f6a7b8c9d0e1f2 keeps its data.", removed.Output[^1]);
        Assert.DoesNotContain(_commands, c => c.StartsWith("parted", StringComparison.Ordinal) || c.StartsWith("wipefs", StringComparison.Ordinal) || c.StartsWith("mkfs", StringComparison.Ordinal));
        Assert.Equal("Refused: there is no repository disk named nas1", (await disks.RemoveAsync("nas1", dryRun: true, Ct)).Output[^1]);
    }

    [Fact]
    public async Task A_LUN_that_is_not_blank_or_changed_size_is_refused_before_anything_is_written()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "LinuxRepositoryDisks runs on a Linux proxy; the fake root has its paths and unit names.");
        var disks = Disks();

        var signature = await disks.PrepareAsync(Request(serial: "6001405aa1b2c3d4e5f6a7b8c9d0e1f3"), dryRun: false, Ct);
        Assert.False(signature.Succeeded);
        Assert.EndsWith("it carries a ext4 signature", signature.Output[^1], StringComparison.Ordinal);

        var resized = await disks.PrepareAsync(Request(size: Size * 2), dryRun: false, Ct);
        Assert.False(resized.Succeeded);
        Assert.Contains("not 8388608 as when it was chosen", resized.Output[^1], StringComparison.Ordinal);

        var foreign = await disks.PrepareAsync(Request(serial: "6001405aa1b2c3d4e5f6a7b8c9d0e1f6"), dryRun: false, Ct);
        Assert.False(foreign.Succeeded);
        Assert.Contains($"the target {Target} shows no LUN with serial 6001405aa1b2c3d4e5f6a7b8c9d0e1f6", foreign.Output[^1], StringComparison.Ordinal);

        var badName = await disks.PrepareAsync(Request(name: "Repo_1"), dryRun: false, Ct);
        Assert.False(badName.Succeeded);

        Assert.DoesNotContain(_commands, c => c.StartsWith("parted", StringComparison.Ordinal) || c.StartsWith("mkfs", StringComparison.Ordinal) || c.Contains("node.startup", StringComparison.Ordinal));
        Assert.False(File.Exists(Registry));
    }

    [Fact]
    public async Task A_file_system_shut_down_after_a_long_path_loss_is_reported_and_mounted_again_once_the_LUN_answers()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "LinuxRepositoryDisks runs on a Linux proxy; the fake root has its paths and unit names.");
        var disks = Disks();
        Assert.True((await disks.PrepareAsync(Request(), dryRun: false, Ct)).Succeeded);
        Assert.Empty(disks.NeedingRemount());

        // XFS shut down: statfs answers, the root does not; the LUN answers again (its partition reads).
        _shutDown = true;
        var disk = Assert.Single(disks.List());
        Assert.False(disk.Mounted);
        Assert.StartsWith("its file system was shut down after I/O errors (Input/output error)", disk.Problem, StringComparison.Ordinal);
        Assert.NotNull(disks.PathRefusal(MountPath("nas1")));
        Assert.Equal(["nas1"], disks.NeedingRemount());

        // The remount stops the agent (its open files keep the file system busy), mounts again, and starts the agent in any case.
        _commands.Clear();
        _shutDown = false;
        var output = await disks.RemountAsync("nas1", "backdafuckup-proxy.service", Ct);
        var unit = LinuxRepositoryDisks.MountUnit(MountPath("nas1"));
        Assert.Equal(["systemctl stop backdafuckup-proxy.service", $"systemctl restart {unit}", "systemctl start backdafuckup-proxy.service"], _commands);
        Assert.Contains($"Repository disk nas1 is mounted again at {MountPath("nas1")}.", output);
        Assert.NotNull(disks.LastRemount("nas1"));
        Assert.Null(disks.LastRemount("other"));
    }

    [Fact]
    public async Task The_targets_of_repository_disks_get_the_longer_iscsi_timeout_now_and_for_the_next_login()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "LinuxRepositoryDisks runs on a Linux proxy; the fake root has its paths and unit names.");
        var disks = Disks();
        Assert.True((await disks.PrepareAsync(Request(), dryRun: false, Ct)).Succeeded);
        foreach (var (session, target, timeout) in new[] { ("session1", Target, "120"), ("session2", OtherTarget, "120") })
        {
            var directory = Path.Combine(_root.FullName, "sys/class/iscsi_session", session);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "targetname"), target + "\n");
            File.WriteAllText(Path.Combine(directory, "recovery_tmo"), timeout + "\n");
        }

        _commands.Clear();
        await disks.EnsureTimeoutsAsync(Ct);

        Assert.Equal([$"iscsiadm -m node -T {Target} -p 192.0.2.8 -o update -n node.session.timeo.replacement_timeout -v 600"], _commands);
        Assert.Equal("600", File.ReadAllText(Path.Combine(_root.FullName, "sys/class/iscsi_session/session1/recovery_tmo")).Trim());
        Assert.Equal("120", File.ReadAllText(Path.Combine(_root.FullName, "sys/class/iscsi_session/session2/recovery_tmo")).Trim());
    }

    [Theory]
    [InlineData("/srv/backdafuckup/nas1", "srv-backdafuckup-nas1.mount")]
    [InlineData("/srv/backdafuckup/nas-1", @"srv-backdafuckup-nas\x2d1.mount")]
    public void Mount_units_are_named_as_systemd_escapes_their_path(string path, string unit) =>
        Assert.Equal(unit, LinuxRepositoryDisks.MountUnit(path));
}
