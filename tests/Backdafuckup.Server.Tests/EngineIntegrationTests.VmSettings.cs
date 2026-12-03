using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Backups with a VM's own settings in its job (spec 2026-12-02-1238).</summary>
public sealed partial class EngineIntegrationTests
{
    [Fact]
    public async Task A_vm_s_own_failure_policy_and_guest_switch_replace_the_job_s_and_the_log_names_them()
    {
        // No agent anywhere; the job backs up crash-consistently with a warning then.
        var plain = _pool.AddVm("plain", DiskSize).VmUuid;
        var strict = _pool.AddVm("strict", DiskSize).VmUuid;
        var off = _pool.AddVm("off", DiskSize).VmUuid;
        var (jobId, _) = await SeedAsync(plain, retention: 2);
        await EnableGuestProcessingAsync(jobId, GuestFailurePolicy.CrashConsistentWithWarning);
        await using (var db = await DbAsync())
        {
            var job = await db.Jobs.Include(j => j.Objects).FirstAsync(j => j.Id == jobId, Ct);
            job.Objects.Single().CachedName = "plain";
            job.Objects.Add(new BackupJobObject { NativeId = strict, CachedName = "strict", Order = 1, Settings = new() { GuestFailurePolicy = GuestFailurePolicy.FailVm } });
            job.Objects.Add(new BackupJobObject { NativeId = off, CachedName = "off", Order = 2, Settings = new() { GuestProcessing = false } });
            await db.SaveChangesAsync(Ct);
        }

        var session = await RunAsync(Services.GetRequiredService<SessionQueue>().EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));

        Assert.Equal(SessionState.Failed, session.State);
        await using var check = await DbAsync();
        var tasks = await check.SessionTasks.Where(t => t.SessionId == session.Id).ToDictionaryAsync(t => t.ObjectName, Ct);
        Assert.Equal((SessionState.Warning, SessionState.Failed, SessionState.Succeeded), (tasks["plain"].State, tasks["strict"].State, tasks["off"].State));
        Assert.Contains("No backdafuckup agent is installed in VM strict", tasks["strict"].Error, StringComparison.Ordinal);
        var points = await check.RestorePoints.Where(r => r.JobId == jobId).ToDictionaryAsync(r => r.VmName, Ct);
        Assert.Equal(["off", "plain"], points.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("crash", points["off"].Consistency);

        var log = await check.SessionLog.Where(l => l.SessionId == session.Id).Select(l => l.Message).ToListAsync(Ct);
        Assert.Contains("strict: Settings that differ from the job: on a guest processing failure: fail the VM.", log);
        Assert.Contains("off: Settings that differ from the job: guest processing off.", log);
        Assert.Contains(log, m => m.StartsWith("off: Guest processing is turned off for off: its snapshot is crash-consistent", StringComparison.Ordinal));
        Assert.DoesNotContain(log, m => m.StartsWith("plain: Settings that differ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_vm_uses_the_sql_server_snapshot_with_its_own_account_while_the_job_uses_vss()
    {
        var vss = _pool.AddVm("files01", DiskSize).VmUuid;
        var sqlVm = _pool.AddVm("sql09", DiskSize).VmUuid;
        var (jobId, _) = await SeedAsync(vss, retention: 2);
        await EnableGuestProcessingAsync(jobId, GuestFailurePolicy.CrashConsistentWithWarning);
        await using (var db = await DbAsync())
        {
            var login = new Credential
            {
                Kind = CredentialKind.SqlServer, Username = "bdfu_own", ProtectedSecret = Services.GetRequiredService<CredentialProtector>().Protect("Own-1"),
                CreatedUtc = DateTimeOffset.UtcNow, UpdatedUtc = DateTimeOffset.UtcNow,
            };
            db.Credentials.Add(login);
            var job = await db.Jobs.Include(j => j.Objects).FirstAsync(j => j.Id == jobId, Ct);
            job.Objects.Single().CachedName = "files01";
            job.Objects.Add(new BackupJobObject
            {
                NativeId = sqlVm, CachedName = "sql09", Order = 1,
                Settings = new() { GuestProcessingMode = GuestProcessingMode.SqlSnapshot, SqlCredentialId = login.Id, SqlSnapshotCopyOnly = true },
            });
            await db.SaveChangesAsync(Ct);
        }

        await using var files = new FakeGuestAgent(Services, vss);
        await using var sql = new FakeGuestAgent(Services, sqlVm) { SqlSnapshotCapable = true };
        await files.StartAsync(Ct);
        await sql.StartAsync(Ct);

        var session = await RunAsync(Services.GetRequiredService<SessionQueue>().EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));

        Assert.Equal(SessionState.Succeeded, session.State);
        lock (files.Commands)
        {
            Assert.Equal([AgentCommandKinds.PrepareBackup, AgentCommandKinds.Freeze, AgentCommandKinds.Thaw], files.Commands);
        }

        lock (sql.Commands)
        {
            Assert.Equal([AgentCommandKinds.PrepareBackup, AgentCommandKinds.Abort, AgentCommandKinds.SqlJob], sql.Commands);
        }

        Assert.Equal(("bdfu_own", true), (sql.LastSqlAccount!.UserName, sql.LastSqlCopyOnly));
        await using var check = await DbAsync();
        var log = await check.SessionLog.Where(l => l.SessionId == session.Id).Select(l => l.Message).ToListAsync(Ct);
        Assert.Contains("sql09: Settings that differ from the job: guest processing with the SQL Server snapshot, SQL Server account 'bdfu_own', copy-only on.", log);
    }

    [Fact]
    public async Task A_missing_agent_is_installed_with_the_vm_s_own_windows_credentials()
    {
        var (vmUuid, _) = _pool.AddVm("sql10", DiskSize);
        _pool.SetGuestAddresses(vmUuid, "10.0.0.8");
        _remote.Reachable.Add("10.0.0.8");
        await using var agent = new FakeGuestAgent(Services, vmUuid);
        _remote.OnStarted = () => agent.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        var (jobId, _) = await SeedAsync(vmUuid, retention: 2);
        var jobAccount = await AddWindowsCredentialAsync(@"CORP\job-admin", "not this one");
        var vmAccount = await AddWindowsCredentialAsync(@"CORP\app-admin", "secret");
        await EnableGuestProcessingAsync(jobId, GuestFailurePolicy.CrashConsistentWithWarning);
        await using (var db = await DbAsync())
        {
            await db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.GuestCredentialId, jobAccount), Ct);
            var vm = await db.JobObjects.SingleAsync(o => o.JobId == jobId, Ct);
            vm.Settings.GuestCredentialId = vmAccount;
            await db.SaveChangesAsync(Ct);
        }

        var session = await RunAsync(Services.GetRequiredService<SessionQueue>().EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));

        Assert.Equal(SessionState.Succeeded, session.State);
        Assert.Equal("application", (await LatestRestorePointAsync()).Consistency);
        lock (_remote.Calls)
        {
            Assert.Contains(@"connect 10.0.0.8 as CORP\app-admin", _remote.Calls);
            Assert.DoesNotContain(_remote.Calls, c => c.Contains("job-admin", StringComparison.Ordinal));
        }

        await using var check = await DbAsync();
        var log = await check.SessionLog.Where(l => l.SessionId == session.Id).Select(l => l.Message).ToListAsync(Ct);
        Assert.Contains(log, m => m.Contains("installing the agent with the VM's own Windows credentials", StringComparison.Ordinal));
        Assert.Contains(@"vm: Settings that differ from the job: agent installation with 'CORP\app-admin'.", log);
    }

    [Fact]
    public async Task A_disk_the_job_leaves_out_is_not_backed_up_follows_a_restore_in_place_and_is_read_in_full_when_taken_in_again()
    {
        var (vmUuid, disks) = _pool.AddVm("data01", DiskSize, DiskSize);
        var (jobId, _) = await SeedAsync(vmUuid, retention: 5);
        await SetDisksAsync(jobId, DiskSelection.Exclude, [new JobExcludedDisk("1", disks[1], "data01 disk 1", DiskSize)]);
        var queue = Services.GetRequiredService<SessionQueue>();

        var first = await RunAsync(queue.EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));

        Assert.Equal(SessionState.Succeeded, first.State);
        var point = await LatestRestorePointAsync();
        Assert.Equal([disks[0]], point.Disks.Select(d => d.SourceDiskId));
        Assert.Contains("vm: Settings that differ from the job: leaves out the disks data01 disk 1.", await LogAsync(first.Id));
        Assert.Contains(await LogAsync(first.Id), m => m.Contains("Disk data01 disk 1 (6.0 MiB) is not backed up: the job leaves it out.", StringComparison.Ordinal));

        // In place of the original: the restored VM's disk 1 is new, and the job leaves that one out now.
        var restore = await RunAsync(queue.EnqueueRestoreAsync(
            new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.OriginalLocation, ReplaceExisting = true, DiskStorage = new Dictionary<string, string>() },
            "data01", "test", Ct));

        // It warns that the left-out disk's data is now only on the replaced VM.
        Assert.Equal(SessionState.Warning, restore.State);
        Assert.Contains(await LogAsync(restore.Id), m => m.Contains("their data is only on the VM this restore replaces", StringComparison.Ordinal));
        var restored = _pool.Records("VM").Single(v => v.Str("name_label") == "data01").Str("uuid");
        await using (var db = await DbAsync())
        {
            var member = await db.JobObjects.SingleAsync(o => o.JobId == jobId, Ct);
            Assert.Equal(restored, member.NativeId);
            var moved = Assert.Single(member.Settings.ExcludedDisks!);
            Assert.NotEqual(disks[1], moved.SourceDiskId);
            Assert.Equal("1", moved.Key);
        }

        var second = await RunAsync(queue.EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));
        Assert.Equal(SessionState.Succeeded, second.State);
        Assert.Equal(["0"], (await LatestRestorePointAsync()).Disks.Select(d => d.DiskKey));
        Assert.DoesNotContain(await LogAsync(second.Id), m => m.Contains("which the VM no longer has", StringComparison.Ordinal));

        // All disks again: disk 1 has no chain yet and is read in full, disk 0 only for its changes.
        await SetDisksAsync(jobId, null, null);
        var third = await RunAsync(queue.EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));
        // The full of the disk taken in again was asked for, so nothing warns.
        Assert.Equal(SessionState.Succeeded, third.State);
        var modes = (await LatestRestorePointAsync()).Disks.ToDictionary(d => d.DiskKey, d => d.Mode);
        Assert.Equal((DiskBackupMode.Cbt, DiskBackupMode.Full), (modes["0"], modes["1"]));
        // That full was asked for: an info line, not a warning about an unexpected full.
        var thirdLog = await LogAsync(third.Id);
        Assert.Contains(thirdLog, m => m.EndsWith("Disk data01 disk 1: full backup: the previous backup left it out.", StringComparison.Ordinal));
        Assert.DoesNotContain(thirdLog, m => m.Contains("full backup because", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_database_on_a_disk_the_job_leaves_out_stays_out_of_vss_the_restore_point_and_the_sql_catalog()
    {
        var (vmUuid, disks) = _pool.AddVm("sql05", DiskSize, DiskSize);
        var (jobId, _) = await SeedAsync(vmUuid, retention: 2);
        await EnableGuestProcessingAsync(jobId, GuestFailurePolicy.CrashConsistentWithWarning);
        await SetDisksAsync(jobId, DiskSelection.Exclude, [new JobExcludedDisk("1", disks[1], "sql05 disk 1", DiskSize)]);
        await using var agent = new FakeGuestAgent(Services, vmUuid) { ArchiveDiskId = disks[1] };
        await agent.StartAsync(Ct);

        var session = await RunAsync(Services.GetRequiredService<SessionQueue>().EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));

        // The guest heard which disk is left out; its volume and the database on it stayed out of VSS.
        Assert.Equal([disks[1]], agent.LastLeaveOutDisks!);
        Assert.Equal(SessionState.Warning, session.State);
        Assert.Equal("application", (await LatestRestorePointAsync()).Consistency);
        var log = await LogAsync(session.Id);
        Assert.Contains(log, m => m.Contains(@"left out of VSS and not in the backup: E:\ (on a disk left out of the VM's backup).", StringComparison.Ordinal));
        Assert.Contains(log, m => m.Contains(@"SQL database MSSQLSERVER\archive is not in the restore point: its files lie on E:\, on a disk left out of the VM's backup", StringComparison.Ordinal));
        await using var db = await DbAsync();
        Assert.Equal(["shop"], await db.SqlDatabases.Select(d => d.Name).ToListAsync(Ct));
    }

    [Fact]
    public async Task When_the_guest_cannot_tell_which_volumes_lie_on_a_disk_left_out_the_session_says_so()
    {
        var (vmUuid, disks) = _pool.AddVm("sql06", DiskSize, DiskSize);
        var (jobId, _) = await SeedAsync(vmUuid, retention: 3);
        await EnableGuestProcessingAsync(jobId, GuestFailurePolicy.CrashConsistentWithWarning);
        await SetDisksAsync(jobId, DiskSelection.Exclude, [new JobExcludedDisk("1", disks[1], "sql06 disk 1", DiskSize)]);
        await using var agent = new FakeGuestAgent(Services, vmUuid) { ArchiveDiskId = disks[1], IgnoresLeftOutDisks = true };
        await agent.StartAsync(Ct);
        var queue = Services.GetRequiredService<SessionQueue>();

        var older = await RunAsync(queue.EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));
        Assert.Contains(await LogAsync(older.Id), m => m.Contains("cannot tell yet which volumes lie on the disks left out of this backup", StringComparison.Ordinal));

        agent.IgnoresLeftOutDisks = false;
        agent.ArchiveDiskWithoutId = true;
        var withoutIds = await RunAsync(queue.EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));
        var log = await LogAsync(withoutIds.Id);
        Assert.Contains(log, m => m.Contains(@"the disks of E:\ give the guest no id", StringComparison.Ordinal) && m.Contains("disk.EnableUUID = TRUE", StringComparison.Ordinal));
        Assert.DoesNotContain(log, m => m.Contains("cannot tell yet", StringComparison.Ordinal));
    }

    private async Task SetDisksAsync(Guid jobId, DiskSelection? disks, List<JobExcludedDisk>? excluded)
    {
        await using var db = await DbAsync();
        var member = await db.JobObjects.SingleAsync(o => o.JobId == jobId, Ct);
        member.Settings.Disks = disks;
        member.Settings.ExcludedDisks = excluded;
        await db.SaveChangesAsync(Ct);
    }
}
