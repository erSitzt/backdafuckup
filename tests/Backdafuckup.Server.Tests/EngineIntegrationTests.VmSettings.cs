using Backdafuckup.Agent.Protocol;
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
}
