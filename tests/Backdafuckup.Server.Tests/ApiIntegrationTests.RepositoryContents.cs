using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>What a repository holds and deleting whole backups from it (spec 2026-12-15-1848).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_repository_shows_its_backups_per_job_copy_job_and_without_job_with_totals()
    {
        var client = await SignedInClientAsync();
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        var other = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Other", Path = Path.Combine(_root, "other") }, Ct));
        async Task<Guid> JobAsync(string name, params (string Id, string Name)[] vms) =>
            (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = name,
                ConnectionId = connection.Id,
                RepositoryId = repository.Id,
                RetentionPoints = 7,
                Schedule = new ScheduleDto("None", "22:00", [], "UTC"),
                Objects = [.. vms.Select(v => new JobObjectDto(v.Id, v.Name))],
                RetryCount = 0,
            }, Ct))).Id;
        var nightly = await JobAsync("Nightly", ("vm-a", "app01"), ("vm-b", "app02"));
        var retired = await JobAsync("Retired", ("vm-c", "app03"));
        var copyJob = Guid.NewGuid(); // a copy job removed since; its copies stay

        var now = DateTimeOffset.UtcNow;
        RestorePointEntity Point(Guid repositoryId, Guid job, string jobName, string vm, string name, DateTimeOffset created, Guid? copy = null, RestorePointState state = RestorePointState.Available) =>
            NewPoint(repositoryId, connection.Id, job, jobName, vm, name, created, copy, state);
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            db.RestorePoints.AddRange(
                Point(repository.Id, nightly, "Nightly", "vm-a", "app01", now.AddDays(-2)),
                Point(repository.Id, nightly, "Nightly", "vm-a", "app01", now.AddHours(-1)),
                Point(repository.Id, nightly, "Nightly", "vm-b", "app02", now.AddHours(-2)),
                Point(repository.Id, nightly, "Nightly", "vm-b", "app02", now.AddHours(-3), state: RestorePointState.Deleting),
                Point(repository.Id, retired, "Retired", "vm-c", "app03", now.AddDays(-9)),
                Point(repository.Id, nightly, "Offsite copy", "vm-a", "app01", now.AddHours(-5), copyJob),
                Point(other.Id, nightly, "Nightly", "vm-a", "app01", now));
            db.SqlBackups.Add(new SqlBackupEntity
            {
                Id = Guid.CreateVersion7(),
                RepositoryId = repository.Id,
                JobId = nightly,
                PlatformId = "lab-pool",
                VmNativeId = "vm-a",
                VmName = "app01",
                Instance = "MSSQLSERVER",
                Kind = SqlBackupKind.Log,
                State = SqlBackupState.Available,
                CreatedUtc = now.AddMinutes(-30),
                NewStoredBytes = 512 << 10,
            });
            await db.SaveChangesAsync(Ct);
        }

        await Ok(client.DeleteAsync($"/api/jobs/{retired}", Ct));

        var contents = (await client.GetFromJsonAsync<RepositoryContentsDto>($"/api/repositories/{repository.Id}/contents", Ct))!;
        Assert.Equal(
            [(RepositoryContentGroupKinds.Job, "Nightly", true), (RepositoryContentGroupKinds.Copy, "Offsite copy", false), (RepositoryContentGroupKinds.None, "Without job", false)],
            contents.Groups.Select(g => (g.Kind, g.Name, g.Exists)).ToArray());

        // The job's objects with their points and SQL Server backups; the point being deleted and the other repository do not count.
        var job = contents.Groups[0];
        Assert.Equal((nightly, 3, 1, (3L << 20) + (512 << 10), 3L << 30), (job.JobId!.Value, job.RestorePoints, job.SqlBackups, job.StoredBytes, job.LogicalBytes));
        Assert.Equal([("app01", 2, 1), ("app02", 1, 0)], job.Objects.Select(o => (o.Name, o.RestorePoints, o.SqlBackups)).ToArray());
        var app01 = job.Objects[0];
        Assert.InRange(app01.OldestUtc!.Value, now.AddDays(-2).AddSeconds(-1), now.AddDays(-2).AddSeconds(1));
        Assert.InRange(app01.NewestUtc!.Value, now.AddMinutes(-30).AddSeconds(-1), now.AddMinutes(-30).AddSeconds(1));
        Assert.Equal((RestorePointObjectKinds.Vm, (string?)null), (app01.ObjectKind, app01.Scope));
        Assert.Empty(app01.Extents);

        Assert.Equal(copyJob, contents.Groups[1].CopyJobId);
        Assert.Equal(["app03"], contents.Groups[2].Objects.Select(o => o.Name));
        Assert.Equal((5, 3, 1, 1, 5L << 30), (contents.RestorePoints, contents.Objects, contents.SqlBackups, contents.Deleting, contents.LogicalBytes));
        Assert.Equal((5L << 20) + (512 << 10), contents.StoredBytes);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/repositories/{Guid.NewGuid()}/contents", Ct)).StatusCode);
        var viewer = await ClientWithRoleAsync("viewer", AppRoles.ReadOnly);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/repositories/{repository.Id}/contents", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_scale_out_repository_shows_the_backups_of_all_its_extents_and_an_extent_only_its_own()
    {
        var client = await SignedInClientAsync();
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var local = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        await Ok(client.PostAsJsonAsync($"/api/repositories/{local.Id}/extents", new AddExtentDto { Name = "E2", Path = Path.Combine(_root, "extent2"), ScaleOutName = "Scale" }, Ct));
        var repositories = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!;
        var scale = repositories.Single(r => r.Name == "Scale");
        var e2 = repositories.Single(r => r.Name == "E2");
        var job = (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Nightly",
            ConnectionId = connection.Id,
            RepositoryId = scale.Id,
            RetentionPoints = 7,
            Schedule = new ScheduleDto("None", "22:00", [], "UTC"),
            Objects = [new JobObjectDto("vm-a", "app01")],
            RetryCount = 0,
        }, Ct))).Id;

        // A chain whose older points stayed on Local after a move of its newer part to E2.
        var now = DateTimeOffset.UtcNow;
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            db.RestorePoints.AddRange(
                NewPoint(local.Id, connection.Id, job, "Nightly", "vm-a", "app01", now.AddDays(-1)),
                NewPoint(e2.Id, connection.Id, job, "Nightly", "vm-a", "app01", now));
            await db.SaveChangesAsync(Ct);
        }

        var whole = (await client.GetFromJsonAsync<RepositoryContentsDto>($"/api/repositories/{scale.Id}/contents", Ct))!;
        var chain = Assert.Single(Assert.Single(whole.Groups).Objects);
        Assert.Equal(2, chain.RestorePoints);
        Assert.Equal(["E2", "Local"], chain.Extents);
        var extent = (await client.GetFromJsonAsync<RepositoryContentsDto>($"/api/repositories/{e2.Id}/contents", Ct))!;
        Assert.Equal((1, "E2"), (Assert.Single(Assert.Single(extent.Groups).Objects).RestorePoints, extent.Name));
    }

    [Fact]
    public async Task Deleting_a_jobs_backups_shows_what_it_keeps_then_one_maintenance_deletes_them_and_frees_their_data()
    {
        var client = await SignedInClientAsync();
        var image = RandomNumberGenerator.GetBytes(2 << 20);
        var first = await BackUpImageAsync(client, "vm1", image);
        var jobId = first.JobId!.Value;
        var repositoryId = first.RepositoryId;
        var second = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{jobId}/run", new RunJobDto(), Ct))).SessionId);
        Assert.Equal("Succeeded", second.Session.State);

        // A point that is immutable for another day stays (S3 Object Lock).
        var kept = NewPoint(repositoryId, first.ConnectionId!.Value, jobId, "Files", first.VmNativeId, "vm1", DateTimeOffset.UtcNow.AddDays(-3));
        kept.ImmutableUntilUtc = DateTimeOffset.UtcNow.AddDays(1);
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            db.RestorePoints.Add(kept);
            await db.SaveChangesAsync(Ct);
        }

        // The choice must be one job, one copy job or those without a job; an operator may not delete.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/repositories/{repositoryId}/delete-backups/preview", new DeleteBackupsDto(JobId: jobId, WithoutJob: true), Ct)).StatusCode);
        var operatorClient = await ClientWithRoleAsync("deleter", AppRoles.Operator);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PostAsJsonAsync($"/api/repositories/{repositoryId}/delete-backups/preview", new DeleteBackupsDto(JobId: jobId), Ct)).StatusCode);

        var preview = await Read<DeleteBackupsPreviewDto>(client.PostAsJsonAsync($"/api/repositories/{repositoryId}/delete-backups/preview", new DeleteBackupsDto(JobId: jobId), Ct));
        Assert.Equal(2, preview.RestorePoints);
        Assert.True(preview.StoredBytes > 0);
        var skipped = Assert.Single(preview.Skipped);
        Assert.Equal(kept.Id, skipped.Id);
        Assert.StartsWith("Immutable until", skipped.Reason, StringComparison.Ordinal);

        // The start checks the count of the preview.
        var changed = await client.PostAsJsonAsync($"/api/repositories/{repositoryId}/delete-backups", new DeleteBackupsDto(JobId: jobId, ExpectedCount: 3), Ct);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Contains("2 restore point(s) to delete now instead of 3", await changed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var started = await Read<DeleteBackupsStartedDto>(client.PostAsJsonAsync($"/api/repositories/{repositoryId}/delete-backups", new DeleteBackupsDto(JobId: jobId, ExpectedCount: 2), Ct));
        Assert.Equal(2, started.RestorePoints);
        var run = await WaitForSessionAsync(client, Assert.Single(started.SessionIds));
        Assert.Equal(("Succeeded", "Delete 2 restore point(s) from Local"), (run.Session.State, run.Session.Name));
        Assert.StartsWith("2 restore point(s) deleted; ", run.Session.Summary, StringComparison.Ordinal);
        Assert.Contains("freed", run.Session.Summary, StringComparison.Ordinal);
        var log = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{run.Session.Id}/log", Ct))!.Select(l => l.Message).ToList();
        Assert.Equal(2, log.Count(l => l.StartsWith("Deleted the restore point of vm1 from ", StringComparison.Ordinal)));

        // Only the immutable point is left; the repository no longer has the other two.
        var left = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={jobId}", Ct))!;
        Assert.Equal([kept.Id], left.Select(p => p.Id));
        var contents = (await client.GetFromJsonAsync<RepositoryContentsDto>($"/api/repositories/{repositoryId}/contents", Ct))!;
        Assert.Equal((1, 0), (contents.RestorePoints, contents.Deleting));
        Assert.Equal(run.Session.Id, contents.LastMaintenance?.SessionId);

        var nothing = await client.PostAsJsonAsync($"/api/repositories/{repositoryId}/delete-backups", new DeleteBackupsDto(JobId: jobId), Ct);
        Assert.Equal(HttpStatusCode.Conflict, nothing.StatusCode);
        Assert.Contains("All 1 restore point(s) are kept: Immutable until", await nothing.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public void A_waiting_maintenance_takes_more_restore_points_to_delete_and_keeps_a_conversion()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var converting = new MaintenanceRequest(true, 32L << 20);
        var merged = MaintenanceRequest.Merge(MaintenanceRequest.Merge(converting, new MaintenanceRequest(false, 0, [a, b])), new MaintenanceRequest(false, 0, [b, c]));
        Assert.Equal((true, 32L << 20), (merged.ConvertToPacks, merged.PackTargetSize));
        Assert.Equal([a, b, c], merged.DeletePoints!);
        Assert.Equal("Delete 3 restore point(s) from Local", merged.SessionName("Local"));
        Assert.Equal("Convert Local to pack files", converting.SessionName("Local"));
        Assert.Equal("Maintenance Local", new MaintenanceRequest(false, 0).SessionName("Local"));
    }

    private static RestorePointEntity NewPoint(Guid repositoryId, Guid connectionId, Guid job, string jobName, string vm, string name, DateTimeOffset created, Guid? copyJob = null, RestorePointState state = RestorePointState.Available) => new()
    {
        Id = Guid.CreateVersion7(),
        RepositoryId = repositoryId,
        JobId = job,
        CopyJobId = copyJob,
        JobName = jobName,
        ConnectionId = connectionId,
        PlatformId = "lab-pool",
        VmNativeId = vm,
        VmName = name,
        CreatedUtc = created,
        Kind = RestorePointKind.Incremental,
        State = state,
        LogicalBytes = 1L << 30,
        NewStoredBytes = 1L << 20,
        Consistency = "crash",
        SqlDatabaseCount = 0,
        DomainController = false,
        SqlBackupSetsRecorded = true,
    };
}
