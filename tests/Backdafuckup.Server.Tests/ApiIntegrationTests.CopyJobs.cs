using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Copy;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Backup copy jobs (spec 2026-11-26-1108): restore points of a backup job copied into another repository under new ids,
/// restorable from there, with the copy job's own retention; a backup run triggers an immediate copy job.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_copy_job_copies_a_backup_jobs_restore_points_into_another_repository_and_keeps_its_own_retention()
    {
        var client = await SignedInClientAsync();
        var image = RandomNumberGenerator.GetBytes(6 << 20);
        Array.Clear(image, 2 << 20, 1 << 20);
        var first = await BackUpImageAsync(client, "cp01", image);
        var copies = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Copies", Path = Path.Combine(_root, "copies") }, Ct));

        // Refused: copies into the backup job's own repository, a scheduled job without a schedule.
        var own = await client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Own", [first.JobId!.Value], first.RepositoryId), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, own.StatusCode);
        Assert.Contains("writes into", await own.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Never", [first.JobId!.Value], copies.Id, Mode: "Scheduled"), Ct)).StatusCode);

        var job = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Offsite", [first.JobId!.Value], copies.Id, RetentionPoints: 1), Ct));
        Assert.Equal((1, "Files"), (job.Pending, Assert.Single(job.SourceJobs)));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Offsite", [first.JobId!.Value], copies.Id), Ct)).StatusCode);

        // The copy job's target cannot be removed from the console while the copy job writes into it, and the answer says why.
        var remove = await client.DeleteAsync($"/api/repositories/{copies.Id}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, remove.StatusCode);
        Assert.Contains("target of the copy job Offsite", await remove.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // The first copy: a new restore point in the copy repository, of no backup job, from the same time.
        var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
        Assert.True(run.Session.State == "Succeeded", run.Session.Summary);

        // The job list opens this run; it is the copy job's first.
        Assert.Equal(run.Session.Id, Assert.Single((await client.GetFromJsonAsync<List<CopyJobDto>>("/api/copy-jobs", Ct))!).LastSessionId);
        Assert.Equal(new SessionJobRunsDto(job.Id, true, 1, 1, null, null, null, null), run.Runs);
        var copy = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={job.Id}", Ct))!);
        Assert.NotEqual(first.Id, copy.Id);
        Assert.Equal((copies.Id, (Guid?)null, first.Id, "Offsite", first.CreatedUtc, first.VmNativeId), (copy.RepositoryId, copy.JobId, copy.CopiedFromId, copy.JobName, copy.CreatedUtc, copy.VmNativeId));
        Assert.Equal(image, await ReadDiskAsync(copy.Id));
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            // No change token travels with a copy: deleting it can never release the original's change tracking.
            Assert.All(await db.RestorePoints.Include(r => r.Disks).Where(r => r.Id == copy.Id).SelectMany(r => r.Disks).ToListAsync(Ct), d => Assert.Null(d.ChangeTokenValue));
            Assert.Equal(CopyItemState.Copied, (await db.CopyJobItems.SingleAsync(i => i.CopyJobId == job.Id, Ct)).State);
        }

        // The backups list shows the copies as a block of the copy job.
        var vm = Assert.Single((await client.GetFromJsonAsync<List<BackupVmDto>>("/api/restore-points/vms", Ct))!, v => v.VmNativeId == first.VmNativeId);
        Assert.Contains(vm.Jobs, j => j.CopyJobId == job.Id && j.PointCount == 1 && j.JobName == "Offsite");
        Assert.Contains(vm.Jobs, j => j.JobId == first.JobId && j.PointCount == 1);

        // A second backup triggers the immediate copy job; the scheduler starts it, and the copy job keeps one copy.
        var backup = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{first.JobId}/run", new RunJobDto(), Ct));
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, backup.SessionId)).Session.State);
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync(Ct))
        {
            Assert.NotNull((await db.CopyJobs.SingleAsync(j => j.Id == job.Id, Ct)).TriggeredUtc);
            var options = _factory.Services.GetRequiredService<IOptions<EngineOptions>>().Value;
            await CopyTriggers.TickAsync(db, _factory.Services.GetRequiredService<SessionQueue>(), options, DateTimeOffset.UtcNow + options.CopyMinInterval, NullLogger.Instance, Ct);
        }

        Guid second;
        await using (var db = await dbFactory.CreateDbContextAsync(Ct))
        {
            second = await db.Sessions.Where(s => s.Kind == SessionKind.Copy && s.CopyJobId == job.Id && s.Id != run.Session.Id).Select(s => s.Id).SingleAsync(Ct);
        }

        var again = await WaitForSessionAsync(client, second);
        Assert.True(again.Session.State == "Succeeded", again.Session.Summary);
        var lines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{second}/log", Ct))!.Select(l => l.Message).ToList();
        Assert.Contains(lines, l => l.Contains("0 B sent", StringComparison.Ordinal) || l.Contains("0 bytes sent", StringComparison.Ordinal) || l.Contains(" were there already", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("Retention: removed restore point of cp01", StringComparison.Ordinal));
        var kept = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={job.Id}", Ct))!);
        Assert.NotEqual(first.Id, kept.CopiedFromId);
        Assert.Equal(2, (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={first.JobId}", Ct))!.Count);
        Assert.Equal(image, await ReadDiskAsync(kept.Id));
        await using (var db = await dbFactory.CreateDbContextAsync(Ct))
        {
            Assert.Null((await db.CopyJobs.SingleAsync(j => j.Id == job.Id, Ct)).TriggeredUtc);
        }

        // A run outside its window copies nothing and continues when the window opens.
        var now = DateTimeOffset.UtcNow;
        var closed = new CopyWindowDto([.. Enum.GetValues<DayOfWeek>()], $"{now.AddHours(2):HH:mm}", $"{now.AddHours(3):HH:mm}", "UTC");
        await Read<CopyJobDto>(client.PutAsJsonAsync($"/api/copy-jobs/{job.Id}", new CopyJobRequestDto("Offsite", [first.JobId!.Value], copies.Id, RetentionPoints: 1, Window: closed, MaxMBps: 10), Ct));
        var outside = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
        Assert.True(outside.Session.State == "Succeeded" && outside.Session.Summary!.StartsWith("Outside its copy window", StringComparison.Ordinal), outside.Session.Summary);
        await using (var db = await dbFactory.CreateDbContextAsync(Ct))
        {
            Assert.True((await db.CopyJobs.SingleAsync(j => j.Id == job.Id, Ct)).ResumePending);
        }

        // Deleted, the job's copies stay.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/copy-jobs/{job.Id}", Ct)).StatusCode);
        Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={job.Id}", Ct))!);
    }

    [Fact]
    public async Task A_copy_job_takes_the_sql_server_backups_along_and_a_point_in_time_restore_uses_the_copies_once_the_originals_are_gone()
    {
        var lab = await SqlLogChainAsync("sql20", publish: false);
        try
        {
            var client = lab.Client;
            var copies = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "SQL copies", Path = Path.Combine(_root, "sql-copies") }, Ct));
            var job = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("SQL offsite", [lab.Point.JobId!.Value], copies.Id), Ct));
            var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
            Assert.True(run.Session.State == "Succeeded", run.Session.Summary);
            Assert.Contains("1 restore point(s) and 2 SQL Server backup(s) copied", run.Session.Summary, StringComparison.Ordinal);

            var dbFactory = _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using (var db = await dbFactory.CreateDbContextAsync(Ct))
            {
                var copiedPoint = await db.RestorePoints.SingleAsync(r => r.CopyJobId == job.Id, Ct);
                Assert.Equal(2, await db.SqlBackups.CountAsync(b => b.CopyJobId == job.Id && b.JobId == null && b.RepositoryId == copies.Id, Ct));
                var copySets = await db.SqlBackupSets.Where(s => s.SqlDatabaseId == lab.ShopId && s.CopyJobId == job.Id).ToListAsync(Ct);
                Assert.Equal(2, copySets.Count(s => s.Kind == SqlBackupSetKind.Log));
                Assert.Equal(copiedPoint.Id, Assert.Single(copySets, s => s.Kind == SqlBackupSetKind.SnapshotFull).RestorePointId);

                // While the originals are there, restores use them; each set counts once.
                var usable = await Sql.SqlRestoreSessionRunner.UsableSetsAsync(db, [lab.ShopId], Ct);
                Assert.Equal(3, usable.Count);
                Assert.All(usable, s => Assert.Null(s.CopyJobId));

                // The originals gone (the backup job's retention): the chain comes from the copies.
                await db.SqlBackups.Where(b => b.JobId == lab.Point.JobId).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, SqlBackupState.Deleting), Ct);
                await db.RestorePoints.Where(r => r.Id == lab.Point.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RestorePointState.Deleting), Ct);
                var chain = await Sql.SqlRestoreSessionRunner.ChooseChainAsync(db, lab.ShopId, null, Ct);
                Assert.Equal((job.Id, copiedPoint.Id), (chain.Base.CopyJobId, chain.Base.RestorePointId));
                Assert.Equal(2, chain.Logs.Count);
                Assert.All(chain.Logs, l => Assert.Equal(job.Id, l.CopyJobId));
                await db.SqlBackups.Where(b => b.JobId == lab.Point.JobId).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, SqlBackupState.Available), Ct);
                await db.RestorePoints.Where(r => r.Id == lab.Point.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RestorePointState.Available), Ct);
            }

            // Nothing new: the next run copies nothing again.
            var again = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
            Assert.StartsWith("Nothing to copy", again.Session.Summary, StringComparison.Ordinal);
        }
        finally
        {
            await lab.DisposeAsync();
        }
    }

    /// <summary>The first disk of a restore point, read back chunk by chunk from its repository.</summary>
    private async Task<byte[]> ReadDiskAsync(Guid restorePointId)
    {
        var access = _factory!.Services.GetRequiredService<RestorePointAccess>();
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct);
        var point = await db.RestorePoints.AsNoTracking().SingleAsync(r => r.Id == restorePointId, Ct);
        using var pinned = await access.PinRestorePointAsync(point, Ct);
        await using var reader = await pinned.Repository.OpenRestorePointAsync(restorePointId, Ct);
        var index = await reader.ReadDiskIndexAsync(reader.Manifest.Disks[0].Key, Ct);
        var disk = new byte[index.DiskSize];
        var buffer = new byte[index.ChunkSize];
        for (var i = 0; i < index.Entries.Length; i++)
        {
            if (!index.Entries[i].IsZero)
            {
                var n = await reader.Chunks.ReadAsync(index.Entries[i], buffer, Ct);
                buffer.AsSpan(0, n).CopyTo(disk.AsSpan(i * index.ChunkSize));
            }
        }

        return disk;
    }
}
