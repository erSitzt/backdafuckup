using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Sql;
using Backdafuckup.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>A VM's own settings in its backup job, through the API (spec 2026-12-02-1238).</summary>
public sealed partial class ApiIntegrationTests
{
    private static readonly ScheduleDto NoSchedule = new("None", "22:00", [], "UTC");

    [Fact]
    public async Task A_vm_s_own_settings_are_saved_kept_when_a_save_leaves_them_out_and_cleared_with_an_empty_object()
    {
        var client = await SignedInClientAsync();
        var (connection, repository) = await PoolAndRepositoryAsync(client);
        var login = await Read<SqlCredentialDto>(client.PostAsJsonAsync("/api/credentials/sql", new SaveSqlCredentialDto("bdfu_sql", "Sql-1", null), Ct));
        var own = new JobObjectSettingsDto
        {
            GuestFailurePolicy = GuestFailurePolicies.FailVm,
            SqlLogBackup = true,
            SqlLogIntervalMinutes = 15,
            SqlCredentialId = login.Id,
            SqlExcludedDatabases = [" archive ", "ARCHIVE", ""],
            GuestProcessing = true,
        };
        var save = new SaveJobDto
        {
            Name = "Per VM", ConnectionId = connection, RepositoryId = repository, RetentionPoints = 3, Schedule = NoSchedule, GuestProcessing = true,
            Objects = [new JobObjectDto("vm-a", "app01", Settings: own), new JobObjectDto("vm-b", "app02")],
        };
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", save, Ct));

        // Stored as set, without what follows the job: guest processing "on" is the job's, the databases once each.
        var stored = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!;
        Assert.Equal(["app01", "app02"], stored.Objects.Select(o => o.Name));
        Assert.Equal(
            own with { GuestProcessing = null, SqlExcludedDatabases = null },
            stored.Objects[0].Settings! with { SqlExcludedDatabases = null });
        Assert.Equal(["archive"], stored.Objects[0].Settings!.SqlExcludedDatabases);
        Assert.Null(stored.Objects[1].Settings);
        Assert.Null(stored.SqlCredentialId); // the account is the VM's own

        // A console that does not know the settings saves the VMs without them, in another order: the settings stay.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/jobs/{job.Id}", save with
        {
            Objects = [new JobObjectDto("vm-b", "app02"), new JobObjectDto("vm-a", "app01")],
        }, Ct)).StatusCode);
        stored = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!;
        Assert.Equal(["app02", "app01"], stored.Objects.Select(o => o.Name));
        Assert.Equal(GuestFailurePolicies.FailVm, stored.Objects[1].Settings?.GuestFailurePolicy);

        // An empty object clears them.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/jobs/{job.Id}", save with
        {
            Objects = [new JobObjectDto("vm-a", "app01", Settings: new JobObjectSettingsDto()), new JobObjectDto("vm-b", "app02")],
        }, Ct)).StatusCode);
        stored = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!;
        Assert.All(stored.Objects, o => Assert.Null(o.Settings));
    }

    [Fact]
    public async Task Settings_of_a_vm_that_the_server_cannot_apply_are_refused_with_the_vm_named()
    {
        var client = await SignedInClientAsync();
        var (connection, repository) = await PoolAndRepositoryAsync(client);
        var login = await Read<SqlCredentialDto>(client.PostAsJsonAsync("/api/credentials/sql", new SaveSqlCredentialDto("bdfu_sql", "Sql-1", null), Ct));
        SaveJobDto Job(string name, params JobObjectDto[] objects) => new()
        {
            Name = name, ConnectionId = connection, RepositoryId = repository, RetentionPoints = 3, Schedule = NoSchedule, GuestProcessing = true, Objects = [.. objects],
        };

        async Task Refused(SaveJobDto job, string expected)
        {
            var response = await client.PostAsJsonAsync("/api/jobs", job, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{response.StatusCode}: {body}");
            Assert.Contains(expected, body, StringComparison.Ordinal);
        }

        await Refused(Job("Bad policy", new JobObjectDto("vm-a", "app01", Settings: new() { GuestFailurePolicy = "Sometimes" })), "app01: unknown failure policy 'Sometimes'");
        await Refused(Job("Bad interval", new JobObjectDto("vm-a", "app01", Settings: new() { SqlLogIntervalMinutes = 7, SqlLogBackup = true, SqlCredentialId = login.Id })),
            "app01: back up the transaction logs every 5, 15 or 30 minutes");
        await Refused(Job("No SQL account", new JobObjectDto("vm-a", "app01", Settings: new() { SqlLogBackup = true })),
            "app01: SQL Server backups need an account with the right to back up the databases (sysadmin); set one for the VM or for the job.");
        await Refused(Job("SQL login to install", new JobObjectDto("vm-a", "app01", Settings: new() { GuestCredentialId = login.Id })),
            "app01: unknown Windows credentials for the agent installation");
        await Refused(Job("Twice", new JobObjectDto("vm-a", "app01"), new JobObjectDto("vm-a", "app01")), "app01: a VM is in a job once.");

        // The log chain of a VM belongs to one job.
        (await client.PostAsJsonAsync("/api/jobs", Job("Logs", new JobObjectDto("vm-a", "app01")) with
        {
            SqlCredentialId = login.Id, SqlBackup = new SqlBackupSettingsDto(Enabled: true, LogIntervalMinutes: 15, FullSchedule: NoSchedule, SystemSchedule: NoSchedule),
        }, Ct)).EnsureSuccessStatusCode();
        await Refused(Job("Logs again", new JobObjectDto("vm-a", "app01", Settings: new() { SqlLogBackup = true, SqlCredentialId = login.Id })),
            "another job already takes them for app01 (job 'Logs')");

        // Computers (and namespaces) have no settings of their own.
        var computers = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        await Refused(Job("Office", new JobObjectDto("computer-1", "PC-01", Settings: new() { GuestFailurePolicy = GuestFailurePolicies.FailVm })) with { ConnectionId = computers.ConnectionId, GuestProcessing = false },
            "Computers have no settings of their own in a job");
    }

    [Fact]
    public async Task Credentials_a_vm_uses_in_a_job_are_not_deleted_and_the_vm_is_named()
    {
        var client = await SignedInClientAsync();
        var (connection, repository) = await PoolAndRepositoryAsync(client);
        var account = await Read<WindowsCredentialDto>(client.PostAsJsonAsync("/api/credentials", new SaveWindowsCredentialDto(@"CORP\install", "secret", null), Ct));
        (await client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Installs", ConnectionId = connection, RepositoryId = repository, RetentionPoints = 3, Schedule = NoSchedule, GuestProcessing = true,
            Objects = [new JobObjectDto("vm-a", "app01", Settings: new() { GuestCredentialId = account.Id })],
        }, Ct)).EnsureSuccessStatusCode();

        var refused = await client.DeleteAsync($"/api/credentials/{account.Id}", Ct);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("VM(s) set to it in a job: app01 in 'Installs' (agent installation)", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_vm_takes_sql_server_log_backups_at_its_own_interval_when_the_job_has_none_and_saving_it_without_drops_its_schedule()
    {
        var client = await SignedInClientAsync();
        var image = WindowsTestDisk.Create([new WindowsTestDisk.Volume('C', 8, new Dictionary<string, byte[]>())]);
        var backupFolder = Path.Combine(_root, "sql-own");
        Directory.CreateDirectory(backupFolder);
        var sql = new ScriptedSqlEnvironment(_ => []) { BackupFolder = backupFolder };
        sql.AddDatabase("shop", @"D:\SQL\shop.mdf", @"L:\Log\shop_log.ldf");
        sql.AddDatabase("archive", @"D:\SQL\archive.mdf", @"L:\Log\archive_log.ldf");
        sql.AddDatabase("scratch", @"D:\SQL\scratch.mdf", @"L:\Log\scratch_log.ldf");
        var login = await Read<SqlCredentialDto>(client.PostAsJsonAsync("/api/credentials/sql", new SaveSqlCredentialDto("bdfu_backup", "Backup-1", null), Ct));
        (Backdafuckup.Server.Data.AgentEntity Agent, CancellationTokenSource Stop, Task Running)? started = null;
        SaveJobDto? saved = null;
        var vmSettings = new JobObjectSettingsDto { SqlLogBackup = true, SqlLogIntervalMinutes = 30, SqlExcludedDatabases = ["archive"] };

        // The job has no log backups and leaves out "scratch"; its one VM turns them on, every 30 minutes, also without "archive".
        var point = await BackUpImageAsync(
            client,
            "sql08",
            image,
            async vm => started = await StartAgentAsync(vm, null, sql, null, [
                new GuestSqlDatabase { Instance = "SQLEXPRESS", Database = "shop", InBackup = true },
                new GuestSqlDatabase { Instance = "SQLEXPRESS", Database = "archive", InBackup = true },
                new GuestSqlDatabase { Instance = "SQLEXPRESS", Database = "scratch", InBackup = true },
            ]),
            job => saved = job with
            {
                GuestProcessingMode = GuestProcessingModes.SqlSnapshot,
                SqlCredentialId = login.Id,
                SqlBackup = new SqlBackupSettingsDto(Enabled: false, LogIntervalMinutes: 60, FullSchedule: NoSchedule, SystemSchedule: NoSchedule, ExcludedDatabases: ["scratch"]),
                Objects = [.. job.Objects.Select(o => o with { Settings = vmSettings })],
            });
        var (_, stop, running) = started ?? throw new InvalidOperationException("The agent did not start.");
        var service = _factory!.Services.GetRequiredService<SqlBackupService>();
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        try
        {
            await service.TickAsync(Ct);
            await service.WaitIdleAsync();

            Assert.Equal([("shop", "L")], sql.LaneBackups.Select(b => (b.Database, b.Type)));
            await using (var db = await dbFactory.CreateDbContextAsync(Ct))
            {
                var schedule = await db.SqlBackupSchedules.SingleAsync(Ct);
                Assert.True(schedule.NextLogUtc > DateTimeOffset.UtcNow && schedule.NextLogUtc!.Value.Minute % 30 == 0, $"next log backup at {schedule.NextLogUtc}");
            }

            var scheduled = Assert.Single((await client.GetFromJsonAsync<List<SqlScheduleDto>>("/api/sql/schedules", Ct))!);
            Assert.Equal(("sql08", 30), (scheduled.VmName, scheduled.LogIntervalMinutes));

            // A shorter interval applies from the save on, not after the next log backup.
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/jobs/{point.JobId}", saved! with
            {
                Objects = [.. saved.Objects.Select(o => o with { Settings = vmSettings with { SqlLogIntervalMinutes = 5 } })],
            }, Ct)).StatusCode);
            await using (var db = await dbFactory.CreateDbContextAsync(Ct))
            {
                Assert.True((await db.SqlBackupSchedules.SingleAsync(Ct)).NextLogUtc <= DateTimeOffset.UtcNow.AddMinutes(5));
            }

            // Without log backups for the VM its schedule goes, and nothing runs for it any more.
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/jobs/{point.JobId}", saved with
            {
                Objects = [.. saved.Objects.Select(o => o with { Settings = new JobObjectSettingsDto() })],
            }, Ct)).StatusCode);
            await using (var db = await dbFactory.CreateDbContextAsync(Ct))
            {
                Assert.Empty(await db.SqlBackupSchedules.ToListAsync(Ct));
            }

            await service.TickAsync(Ct);
            await service.WaitIdleAsync();
            Assert.Single(sql.LaneBackups);
            Assert.Empty((await client.GetFromJsonAsync<List<SqlScheduleDto>>("/api/sql/schedules", Ct))!);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task The_disks_a_vm_leaves_out_are_chosen_from_the_pools_list_saved_and_checked()
    {
        var client = await SignedInClientAsync();
        var (connection, repository) = await PoolAndRepositoryAsync(client);
        var (vmUuid, disks) = _pool.AddVm("files01", 4L << 20, 4L << 20, 2L << 20);
        _pool.RenameDisk(disks[2], "files01 swap [NOBAK]");

        var listed = (await client.GetFromJsonAsync<List<VmDiskDto>>($"/api/connections/{connection}/vms/{vmUuid}/disks", Ct))!;
        Assert.Equal(
            [("0", disks[0], true, (string?)null), ("1", disks[1], false, null), ("2", disks[2], false, "its name contains [NOBAK]")],
            listed.Select(d => (d.Key, d.SourceDiskId, d.System, d.NotBackedUp)));
        var missing = await client.GetAsync($"/api/connections/{connection}/vms/{Guid.NewGuid()}/disks", Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("has no VM", await missing.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var data = new JobExcludedDiskDto(listed[1].Key, listed[1].SourceDiskId, listed[1].Name, listed[1].CapacityBytes);
        SaveJobDto Job(JobObjectSettingsDto? first, JobObjectSettingsDto? second = null) => new()
        {
            Name = "Disks", ConnectionId = connection, RepositoryId = repository, RetentionPoints = 3, Schedule = NoSchedule,
            Objects = [new JobObjectDto(vmUuid, "files01", Settings: first), new JobObjectDto("vm-b", "app02", Settings: second)],
        };

        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", Job(
            new JobObjectSettingsDto { Disks = DiskSelections.Exclude, ExcludedDisks = [data, data] },
            new JobObjectSettingsDto { Disks = DiskSelections.SystemOnly, ExcludedDisks = [data] }), Ct));
        var stored = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!;
        Assert.Equal(DiskSelections.Exclude, stored.Objects[0].Settings!.Disks);
        Assert.Equal([data], stored.Objects[0].Settings!.ExcludedDisks);
        Assert.Equal(new JobObjectSettingsDto { Disks = DiskSelections.SystemOnly }, stored.Objects[1].Settings);

        // All disks again: nothing differs from the job any more.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/jobs/{job.Id}", Job(new JobObjectSettingsDto { Disks = DiskSelections.All, ExcludedDisks = [data] }, new JobObjectSettingsDto()), Ct)).StatusCode);
        stored = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!;
        Assert.All(stored.Objects, o => Assert.Null(o.Settings));

        async Task Refused(JobObjectSettingsDto settings, string expected)
        {
            var response = await client.PutAsJsonAsync($"/api/jobs/{job.Id}", Job(settings), Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{response.StatusCode}: {body}");
            Assert.Contains(expected, body, StringComparison.Ordinal);
        }

        await Refused(new JobObjectSettingsDto { Disks = "Some" }, "files01: unknown choice of disks 'Some'. Use All, SystemOnly or Exclude.");
        await Refused(new JobObjectSettingsDto { Disks = DiskSelections.Exclude, ExcludedDisks = [] }, "files01: choose the disks to leave out, or back up all disks.");
        await Refused(new JobObjectSettingsDto { Disks = DiskSelections.Exclude, ExcludedDisks = [data with { SourceDiskId = " " }] },
            "files01: a disk to leave out needs its slot and its id, as the VM's list of disks names them.");
    }

    private async Task<(Guid Connection, Guid Repository)> PoolAndRepositoryAsync(HttpClient client)
    {
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        return (connection.Id, repository.Id);
    }
}
