using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Server.Data;
using Backdafuckup.Testing.HyperV;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Reference points of a Hyper-V disk nobody writes to (a VM that is off): its RCT id stays the same over backups, and a
/// released change token removes only the reference point it names (spec 2026-12-13-2014, Task 5).
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Backups_of_an_unchanged_hyperv_disk_release_the_superseded_reference_point_and_keep_the_newest_one()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01")) { KeepRctIdWithoutWrites = true };
        var vm = host.AddVm("app01", 16L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));
        vm.State = "off";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [host], "hv01.lab.example", stop.Token);
        try
        {
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V off", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(vm.Id).ToString("D"), "app01")], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var first = Assert.Single(await ReferencePointsAsync(host));

            // Nothing wrote: the same RCT id, a reference point of its own, and the first one goes (the token names it).
            var second = await RunVsphereJobAsync(client, job.Id);
            var secondReference = Assert.Single(await ReferencePointsAsync(host));
            Assert.NotEqual(first.Id, secondReference.Id);
            Assert.Equal(first.RctIds, secondReference.RctIds);
            Assert.Contains(second.Log, l => l.Contains($"Removed the reference point {first.Id} of VM {vm.Id} on HV01", StringComparison.Ordinal));
            var points = await PointsOldestFirstAsync(client, job.Id);
            Assert.Equal(0L, (await ReadBytesAsync(client, points[1].Id))["scsi0:0"]);
            var token = Assert.Single(await TokensAsync(points[1].Id));
            Assert.Equal(new HyperVTokens.ChangeTokenValue(first.RctIds![0], 16L << 20, secondReference.Id), HyperVTokens.Parse(token!));
            await AssertHyperVPointAsync(points[1], vm);

            // A token an older version wrote names no reference point: it finds them by the RCT id, which the newest one
            // carries too. That one is the VM's newest and stays; the superseded one goes.
            await SetTokenAsync(points[1].Id, HyperVTokens.Format(first.RctIds![0], 16L << 20));
            var third = await RunVsphereJobAsync(client, job.Id);
            var thirdReference = Assert.Single(await ReferencePointsAsync(host));
            Assert.NotEqual(secondReference.Id, thirdReference.Id);
            Assert.Contains(third.Log, l => l.Contains($"Removed the reference point {secondReference.Id}", StringComparison.Ordinal));
            Assert.Contains(third.Log, l => l.Contains($"Kept the reference point {thirdReference.Id} of VM {vm.Id} on HV01: the released change token names only RCT ids", StringComparison.Ordinal));

            // Deleting the oldest restore point, which still has such a token (the old version never released it), keeps the
            // newest reference point: the next backup is incremental and reads nothing.
            await SetTokenAsync(points[0].Id, HyperVTokens.Format(first.RctIds![0], 16L << 20));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/restore-points/{points[0].Id}", Ct)).StatusCode);
            Assert.Equal(thirdReference.Id, Assert.Single(await ReferencePointsAsync(host)).Id);
            var fourth = await RunVsphereJobAsync(client, job.Id);
            Assert.DoesNotContain(fourth.Log, l => l.Contains("Full via", StringComparison.Ordinal));
            var latest = (await PointsOldestFirstAsync(client, job.Id))[^1];
            Assert.Equal(0L, (await ReadBytesAsync(client, latest.Id))["scsi0:0"]);
            await AssertHyperVPointAsync(latest, vm);

            // Deleting a restore point whose token names its (already superseded) reference point removes nothing else.
            var newest = Assert.Single(await ReferencePointsAsync(host));
            var middle = (await PointsOldestFirstAsync(client, job.Id))[^2];
            await SetTokenAsync(middle.Id, HyperVTokens.Format(first.RctIds![0], 16L << 20, thirdReference.Id));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/restore-points/{middle.Id}", Ct)).StatusCode);
            Assert.Equal(newest.Id, Assert.Single(await ReferencePointsAsync(host)).Id);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    private async Task<List<HyperVArtifact>> ReferencePointsAsync(FakeHyperVHost host) =>
        [.. (await host.ArtifactsAsync(Ct)).Where(a => a.Kind == HyperVArtifact.ReferencePoint)];

    private async Task<List<RestorePointDto>> PointsOldestFirstAsync(HttpClient client, Guid jobId) =>
        [.. (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={jobId}", Ct))!.OrderBy(p => p.CreatedUtc)];

    private async Task<List<string?>> TokensAsync(Guid restorePointId)
    {
        await using var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct);
        return await db.RestorePointDisks.Where(d => d.RestorePointId == restorePointId).Select(d => d.ChangeTokenValue).ToListAsync(Ct);
    }

    /// <summary>The restore point's disks get <paramref name="value"/> as their change token (as a database of an older version has them).</summary>
    private async Task SetTokenAsync(Guid restorePointId, string value)
    {
        await using var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct);
        await db.RestorePointDisks.Where(d => d.RestorePointId == restorePointId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ChangeTokenKind, HyperVTokens.Kind).SetProperty(d => d.ChangeTokenValue, value), Ct);
    }
}
