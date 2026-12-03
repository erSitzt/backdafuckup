using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Testing.Xapi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Restores of VMs whose restore point lacks disks: created empty, or left out (spec 2026-12-02-1238, P4).</summary>
public sealed partial class EngineIntegrationTests
{
    [Fact]
    public async Task A_restore_can_leave_out_the_disks_the_restore_point_does_not_contain()
    {
        var (vmUuid, disks) = _pool.AddVm("files02", DiskSize, DiskSize / 2);
        _pool.RenameDisk(disks[1], "files02 scratch [NOBAK]");
        var (jobId, _) = await SeedAsync(vmUuid, retention: 2);
        var queue = Services.GetRequiredService<SessionQueue>();
        Assert.Equal(SessionState.Succeeded, (await RunAsync(queue.EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct))).State);
        var point = await LatestRestorePointAsync();
        var targetSr = _pool.Uuid("SR", _pool.SecondSrRef);

        var restore = await RunAsync(queue.EnqueueRestoreAsync(
            new RestoreRequestDto
            {
                RestorePointId = point.Id, VmName = "files02-lean", DiskStorage = point.Disks.ToDictionary(d => d.DiskKey, _ => targetSr), LeaveOutDisksNotBackedUp = true,
            },
            "files02", "test", Ct));

        // XCP-ng imports the VM with a stand-in for the disk; the stand-in goes right after.
        Assert.Equal(SessionState.Succeeded, restore.State);
        var restored = _pool.Records("VM").Single(v => v.Str("name_label") == "files02-lean");
        var vbds = _pool.Records("VBD").Where(b => b.Str("VM") == RefOf("VM", restored.Str("uuid")) && b.Str("type") == "Disk").ToList();
        Assert.Equal("0", Assert.Single(vbds).Str("userdevice"));
        Assert.DoesNotContain(_pool.Records("VDI"), v => v.Str("name_label").EndsWith("(stand-in)", StringComparison.Ordinal));
        // The import gave the halted VM's disks as attached; the reset let the stand-in's VBD go.
        Assert.Equal([restored.Str("uuid")], _pool.PowerStateResets);
        var log = await LogAsync(restore.Id);
        Assert.Contains(log, m => m.EndsWith("The disk(s) files02 scratch [NOBAK] are not in the restore point and are left out of the restored VM.", StringComparison.Ordinal));
        Assert.Contains(log, m => m.Contains("needs \"nofail\" for them in /etc/fstab", StringComparison.Ordinal));
        Assert.Contains(log, m => m.Contains("Disk files02 scratch [NOBAK] is not in the restore point and is left out of the VM.", StringComparison.Ordinal));
        Assert.DoesNotContain(log, m => m.Contains("created empty", StringComparison.Ordinal));
        await using var db = await DbAsync();
        Assert.All(await db.Artifacts.Where(a => a.SessionId == restore.Id).ToListAsync(Ct), a => Assert.Equal(Core.Operations.ArtifactState.Done, a.State));
    }

    [Fact]
    public async Task A_restore_warns_when_the_boot_disk_is_missing_and_when_the_replaced_vm_holds_the_only_copy_of_a_disk()
    {
        var (vmUuid, disks) = _pool.AddVm("app07", DiskSize, DiskSize);
        var (jobId, _) = await SeedAsync(vmUuid, retention: 2);
        await SetDisksAsync(jobId, DiskSelection.Exclude, [new JobExcludedDisk("0", disks[0], "app07 disk 0", DiskSize)]);
        var queue = Services.GetRequiredService<SessionQueue>();
        Assert.NotEqual(SessionState.Failed, (await RunAsync(queue.EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct))).State);
        var point = await LatestRestorePointAsync();

        var restore = await RunAsync(queue.EnqueueRestoreAsync(
            new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.OriginalLocation, ReplaceExisting = true, DiskStorage = new Dictionary<string, string>() },
            "app07", "test", Ct));

        Assert.Equal(SessionState.Warning, restore.State);
        var log = await LogAsync(restore.Id);
        Assert.Contains(log, m => m.Contains("The restore point does not contain app07 disk 0, the disk app07 boots from: the restored VM does not start.", StringComparison.Ordinal));
        Assert.Contains(log, m => m.Contains("The disk(s) app07 disk 0 are not in the restore point: their data is only on the VM this restore replaces (kept, renamed and shut down).", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disks_are_not_left_out_of_a_vm_that_resumes_from_memory()
    {
        var (vmUuid, disks) = _pool.AddVm("resume-nobak", DiskSize, DiskSize / 2);
        _pool.RenameDisk(disks[1], "swap [NOBAK]");
        var (jobId, _) = await SeedAsync(vmUuid, retention: 2);
        await WithMemoryAsync(jobId);
        Assert.Equal(SessionState.Succeeded, (await RunAsync(Services.GetRequiredService<SessionQueue>().EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct))).State);
        var point = await LatestRestorePointAsync();
        var vms = _pool.Records("VM").Count;

        var refused = await RestoreAsync(point, new RestoreRequestDto { RestorePointId = point.Id, VmName = "resume-copy", ResumeWithMemory = true, LeaveOutDisksNotBackedUp = true });

        Assert.Equal(SessionState.Failed, refused.State);
        Assert.Contains(await LogAsync(refused.Id), m => m.Contains("the disks not in the restore point (swap [NOBAK]) cannot be left out then", StringComparison.Ordinal));
        Assert.Equal(vms, _pool.Records("VM").Count);
    }
}
