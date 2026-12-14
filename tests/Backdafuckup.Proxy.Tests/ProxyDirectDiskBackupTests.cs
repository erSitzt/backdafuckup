using System.Text.Json;
using Backdafuckup.Core.Arrays;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.DataMover;
using Backdafuckup.Storage;
using Backdafuckup.Testing.Arrays;
using Backdafuckup.Testing.Proxy;
using Backdafuckup.Vhdx;

namespace Backdafuckup.Proxy.Tests;

/// <summary>
/// Backups on the proxy that holds the repository from sources it reads itself (spec 2026-11-24-1246, stage 4): disks of a
/// VMFS datastore on an array snapshot LUN open there (one volume per LUN, shared and closed again), the check of unchanged
/// regions, a Hyper-V checkpoint's frozen VHDX file on the host (spec 2026-12-13-2014, Task 5), and refusals that leave
/// the disk to the server.
/// </summary>
public sealed class ProxyDirectDiskBackupTests : IAsyncDisposable
{
    private const int ChunkSize = 1 << 20;
    private const long DiskBytes = 8L << 20;
    private const long FileOffset = 4L << 20;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("bdfu-direct-");
    private readonly FakeVmfsReader _vmfs = new();
    private readonly Dictionary<string, MemoryOpenDevice> _devices = new(StringComparer.Ordinal);
    private readonly List<string> _log = [];
    private LocalDirectoryRepository? _repository;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_repository is not null)
        {
            await _repository.DisposeAsync();
        }

        _root.Delete(recursive: true);
    }

    private ProxyDirectDiskBackup Direct() => new(handle => _devices.GetValueOrDefault(handle), _log.Add, _vmfs);

    /// <summary>A LUN with the fake datastore and two disks on it; what each reads as.</summary>
    private (byte[] Lun, byte[] First, byte[] Second) Lun()
    {
        var first = new byte[DiskBytes];
        var second = new byte[DiskBytes];
        new Random(3).NextBytes(first.AsSpan(0, 3 << 20));
        new Random(5).NextBytes(second.AsSpan(1 << 20, 2 << 20));
        var lun = FakeVmfsReader.NewLun(FileOffset + (2 * DiskBytes) + (1 << 20));
        first.CopyTo(lun, FileOffset);
        second.CopyTo(lun, FileOffset + DiskBytes);
        _vmfs.Files["vm1/vm1.vmdk"] = new FakeVmfsReader.FakeFile(FileOffset, DiskBytes, [new DiskExtent(0, 3 << 20)]);
        _vmfs.Files["vm1/vm1_1.vmdk"] = new FakeVmfsReader.FakeFile(FileOffset + DiskBytes, DiskBytes, [new DiskExtent(1 << 20, 2 << 20)]);
        _devices["lun-1"] = new MemoryOpenDevice("sdc", lun, "60002ac0000000000000000a00000001");
        return (lun, first, second);
    }

    private static DirectDiskRequest Request(string key, string path, Guid? baseId = null, int unchanged = 0) =>
        new(key, string.Empty, DiskBytes, ChunkSize, baseId, baseId is null ? null : key, 4)
        {
            Source = new DirectDiskSource
            {
                Kind = DirectSourceKinds.Vmfs,
                Handle = "lun-1",
                Array = new ArrayDiskFacts("datastore-1", StorageLayout.Vmfs6, [new ArrayChainMember(path, DiskBytes, DiskBytes)]),
                Where = "array snapshot bdfu-0001 (proxy01 /dev/sdc)",
            },
            UnchangedCheckRegions = unchanged,
        };

    private async Task<LocalDirectoryRepository> RepositoryAsync() => _repository ??= await LocalDirectoryRepository.CreateAsync(Path.Combine(_root.FullName, "repo"), Ct, ChunkSize);

    /// <summary>Backs the disks up through <see cref="ProxyDirectDiskBackup"/> at once and commits the restore point.</summary>
    private Task<(Guid Id, DirectDiskAnswer[] Answers)> BackupAsync(ProxyDirectDiskBackup direct, ChangedExtents changes, Guid? baseId, params (string Key, string Path)[] disks) =>
        BackupAsync(direct, changes, baseId, (key, path) => Request(key, path, baseId, baseId is null ? 0 : 8), disks);

    private async Task<(Guid Id, DirectDiskAnswer[] Answers)> BackupAsync(
        ProxyDirectDiskBackup direct, ChangedExtents changes, Guid? baseId, Func<string, string, DirectDiskRequest> request, params (string Key, string Path)[] disks)
    {
        var repository = await RepositoryAsync();
        var id = Guid.CreateVersion7();
        using var pin = baseId is { } pinned ? repository.Pin(pinned) : null;
        await using var writer = repository.BeginWrite(id, "vm1", pin);
        var json = JsonSerializer.SerializeToUtf8Bytes(changes, HostedDiskBackup.Json);
        var answers = await Task.WhenAll(disks.Select(async d =>
        {
            var answer = await direct.BackupAsync(request(d.Key, d.Path), json, repository, writer, new Progress<string>(), Ct);
            return JsonSerializer.Deserialize<DirectDiskAnswer>(answer.Span, HostedDiskBackup.Json)!;
        }));
        await writer.CommitAsync(
            new RestorePointManifest
            {
                RestorePointId = id,
                RepositoryId = repository.Info.RepositoryId,
                CreatedUtc = DateTimeOffset.UtcNow,
                Kind = baseId is null ? RestorePointKind.Full : RestorePointKind.Incremental,
                BaseRestorePointId = baseId,
                Source = new ManifestSource(HypervisorKind.VSphere, "vcenter", "vm-1", "vm1", null),
                Vm = new VmDescriptor { VmId = "vm-1", Name = "vm1" },
                Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
                Disks = [.. disks.Select((d, i) => new ManifestDisk { Key = d.Key, SourceDiskId = d.Key, Name = d.Path, CapacityBytes = DiskBytes, Index = answers[i].Index, Stats = answers[i].Stats })],
            },
            Ct);
        return (id, answers);
    }

    private async Task<byte[]> RestoreAsync(Guid id, string key)
    {
        await using var reader = await (await RepositoryAsync()).OpenRestorePointAsync(id, Ct);
        var image = await RestorePointDiskImage.OpenAsync(reader, key, Ct);
        var content = new byte[image.Capacity];
        await image.ReadAsync(0, content, Ct);
        return content;
    }

    [Fact]
    public async Task Disks_of_a_vmfs_datastore_on_a_lun_are_backed_up_on_the_proxy_with_the_volume_opened_once()
    {
        var (_, first, second) = Lun();
        var direct = Direct();

        var (id, answers) = await BackupAsync(direct, ChangedExtents.Full("first backup"), null, ("scsi0:0", "vm1/vm1.vmdk"), ("scsi0:1", "vm1/vm1_1.vmdk"));

        Assert.Equal(["array-vmfs-direct", "array-vmfs-direct"], answers.Select(a => a.Stats.Transport));
        Assert.Equal(first, await RestoreAsync(id, "scsi0:0"));
        Assert.Equal(second, await RestoreAsync(id, "scsi0:1"));
        Assert.Equal(1, _vmfs.VolumesOpened);
        Assert.Contains(_log, l => l.Contains("(vm1/vm1.vmdk) from array snapshot bdfu-0001 (proxy01 /dev/sdc) (/dev/sdc, VMFS 6.82)", StringComparison.Ordinal));

        // Closed again with the last disk: the next backup opens the volume anew.
        await BackupAsync(direct, ChangedExtents.Full("again"), null, ("scsi0:0", "vm1/vm1.vmdk"));
        Assert.Equal(2, _vmfs.VolumesOpened);
    }

    [Fact]
    public async Task Unchanged_regions_are_compared_with_the_base_restore_point_on_the_proxy()
    {
        var (lun, _, _) = Lun();
        var direct = Direct();
        var (full, _) = await BackupAsync(direct, ChangedExtents.Full("first backup"), null, ("scsi0:0", "vm1/vm1.vmdk"));

        // Nothing changed, and nothing differs: the check passes.
        var (_, same) = await BackupAsync(direct, new ChangedExtents(false, null, []), full, ("scsi0:0", "vm1/vm1.vmdk"));
        Assert.Equal(("cbt-unchanged", 0), (same[0].Verification!.Method, same[0].Verification!.Mismatches));
        Assert.True(same[0].Verification!.Regions > 0);

        // Data that change tracking says is unchanged reads differently: the check fails (the server then drops the point).
        lun[FileOffset + 10] ^= 0xFF;
        var (_, differs) = await BackupAsync(direct, new ChangedExtents(false, null, []), full, ("scsi0:0", "vm1/vm1.vmdk"));
        Assert.False(differs[0].Verification!.Passed);
    }

    [Fact]
    public async Task A_disk_the_proxy_cannot_read_itself_is_refused_before_anything_is_written()
    {
        Lun();
        _vmfs.Files["vm1/vm1.vmdk"] = _vmfs.Files["vm1/vm1.vmdk"] with { InUse = true };
        var repository = await RepositoryAsync();
        await using var writer = repository.BeginWrite(Guid.CreateVersion7(), "vm1", null);
        var changes = JsonSerializer.SerializeToUtf8Bytes(ChangedExtents.Full("first backup"), HostedDiskBackup.Json);

        var refused = await Assert.ThrowsAsync<DirectSourceUnavailableException>(() =>
            Direct().BackupAsync(Request("scsi0:0", "vm1/vm1.vmdk"), changes, repository, writer, new Progress<string>(), Ct));
        Assert.StartsWith("Disk scsi0:0 cannot be read from the VMFS datastore on array snapshot bdfu-0001 (proxy01 /dev/sdc) on this proxy: vm1/vm1.vmdk was open for writing", refused.Message, StringComparison.Ordinal);

        // No VMFS reader in this agent, an unknown kind: refused as well.
        var none = new ProxyDirectDiskBackup(handle => _devices.GetValueOrDefault(handle));
        Assert.Equal("This proxy agent has no VMFS reader.",
            (await Assert.ThrowsAsync<DirectSourceUnavailableException>(() => none.BackupAsync(Request("scsi0:0", "vm1/vm1.vmdk"), changes, repository, writer, new Progress<string>(), Ct))).Message);
        var other = Request("scsi0:0", "vm1/vm1.vmdk") with { Source = new DirectDiskSource { Kind = "iscsi-raw" } };
        Assert.Equal("This proxy agent does not read sources of kind 'iscsi-raw'.",
            (await Assert.ThrowsAsync<DirectSourceUnavailableException>(() => Direct().BackupAsync(other, changes, repository, writer, new Progress<string>(), Ct))).Message);
        Assert.Equal(0, _devices["lun-1"].ReadBytes - FakeVmfsReader.Magic.Length);
    }

    /// <summary>A frozen VHDX file as a Hyper-V checkpoint leaves it: 3 MiB of data, then what <paramref name="change"/> writes.</summary>
    private async Task<(string Path, byte[] Content)> FrozenVhdxAsync(string name, Guid diskId, Action<byte[]>? change = null)
    {
        var content = new byte[DiskBytes];
        new Random(11).NextBytes(content.AsSpan(0, 3 << 20));
        change?.Invoke(content);
        var file = Path.Combine(_root.FullName, name);
        var writer = VhdxWriter.Create(FileVhdxTarget.Create(file), new VhdxCreateOptions(DiskBytes, diskId));
        await using (writer)
        {
            await writer.WriteAsync(0, content, Ct);
            await writer.CompleteAsync(Ct);
        }

        return (file, content);
    }

    private static DirectDiskRequest VhdxRequest(string key, string file, Guid? diskId, Guid? baseId = null, long capacity = DiskBytes) =>
        new(key, string.Empty, capacity, ChunkSize, baseId, baseId is null ? null : key, 4)
        {
            Source = new DirectDiskSource { Kind = DirectSourceKinds.HyperVVhdx, Path = file, Chain = [file], DiskId = diskId, Where = "host HV01" },
        };

    [Fact]
    public async Task A_hyperv_checkpoints_frozen_vhdx_file_is_backed_up_on_its_host_in_full_and_then_only_where_rct_reports_changes()
    {
        var diskId = Guid.NewGuid();
        var (first, firstContent) = await FrozenVhdxAsync("app01-0_00000002.frozen.vhdx", diskId);
        var direct = Direct();

        var (full, answers) = await BackupAsync(direct, ChangedExtents.Full("first backup"), null, (key, file) => VhdxRequest(key, file, diskId), ("scsi0:0", first));
        Assert.Equal("vhdx-direct", answers[0].Stats.Transport);
        Assert.Equal(firstContent, await RestoreAsync(full, "scsi0:0"));
        Assert.Contains(_log, l => l == $"Backing up disk scsi0:0 from {first} on host HV01 ({Environment.MachineName}) directly into {_repository!.Info.Location}.");

        // The next checkpoint's file; RCT reports one changed range: only that is read.
        var (second, secondContent) = await FrozenVhdxAsync("app01-0_00000003.frozen.vhdx", diskId, c => new Random(13).NextBytes(c.AsSpan(5 << 20, 64 << 10)));
        var (incremental, changed) = await BackupAsync(
            direct, new ChangedExtents(false, null, [new DiskExtent(5L << 20, 64 << 10)]), full, (key, file) => VhdxRequest(key, file, diskId, full), ("scsi0:0", second));
        Assert.Equal(secondContent, await RestoreAsync(incremental, "scsi0:0"));
        Assert.InRange(changed[0].Stats.ReadBytes, 64 << 10, ChunkSize);
    }

    [Fact]
    public async Task A_frozen_vhdx_file_that_does_not_match_the_checkpoint_or_cannot_be_read_is_refused_before_anything_is_written()
    {
        var diskId = Guid.NewGuid();
        var (file, _) = await FrozenVhdxAsync("app01-0_00000002.frozen.vhdx", diskId);
        var repository = await RepositoryAsync();
        await using var writer = repository.BeginWrite(Guid.CreateVersion7(), "vm1", null);
        var changes = JsonSerializer.SerializeToUtf8Bytes(ChangedExtents.Full("first backup"), HostedDiskBackup.Json);
        async Task<string> RefusedAsync(DirectDiskRequest request) =>
            (await Assert.ThrowsAsync<DirectSourceUnavailableException>(() => Direct().BackupAsync(request, changes, repository, writer, new Progress<string>(), Ct))).Message;
        var where = $"host HV01 ({Environment.MachineName})";

        Assert.Equal($"Disk scsi0:0 is {16L << 20} bytes at the checkpoint, {file} on {where} {DiskBytes}.", await RefusedAsync(VhdxRequest("scsi0:0", file, diskId, capacity: 16L << 20)));
        var other = Guid.NewGuid();
        Assert.Equal($"{file} on {where} is the virtual disk {diskId:D}, disk scsi0:0 the virtual disk {other:D}.", await RefusedAsync(VhdxRequest("scsi0:0", file, other)));
        var missing = Path.Combine(_root.FullName, "gone.frozen.vhdx");
        Assert.StartsWith($"The frozen file {missing} of disk scsi0:0 cannot be read on {where}: ", await RefusedAsync(VhdxRequest("scsi0:0", missing, diskId)), StringComparison.Ordinal);
        var garbage = Path.Combine(_root.FullName, "garbage.vhdx");
        await File.WriteAllBytesAsync(garbage, new byte[1 << 20], Ct);
        Assert.StartsWith($"The frozen file {garbage} of disk scsi0:0 cannot be read on {where}: ", await RefusedAsync(VhdxRequest("scsi0:0", garbage, diskId)), StringComparison.Ordinal);

        // Only VHDX files, by their full path: no other file of the host.
        var vmdk = Path.Combine(_root.FullName, "app01.vmdk");
        Assert.Equal($"{vmdk} (disk scsi0:0) is not the full path of a VHDX file on {where}.", await RefusedAsync(VhdxRequest("scsi0:0", vmdk, diskId)));
        Assert.Equal($"app01.vhdx (disk scsi0:0) is not the full path of a VHDX file on {where}.", await RefusedAsync(VhdxRequest("scsi0:0", "app01.vhdx", diskId)));
        Assert.Equal("The request for disk scsi0:0 names no VHDX file.", await RefusedAsync(VhdxRequest("scsi0:0", string.Empty, diskId)));
        Assert.Empty(_log);
    }
}
