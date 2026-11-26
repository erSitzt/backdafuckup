using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Scale-out repositories with an extent on a backup proxy (spec 2026-11-24-1246): it is created there by the proxy's
/// agent, new chains are placed by the room the proxy reports, chains move to it and back with their ids, two extents on
/// one volume of a proxy are refused, and a proxy that goes away leaves its extent offline.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_scale_out_takes_an_extent_on_a_proxy_places_chains_there_and_moves_them_both_ways()
    {
        var client = await SignedInClientAsync();
        var image = RandomNumberGenerator.GetBytes(4 << 20);
        var first = await BackUpImageAsync(client, "vm1", image);
        var jobId = first.JobId!.Value;
        var vm1 = first.VmNativeId;
        var local = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Name == "Local");

        async Task<SessionDetailDto> RunAsync(Guid job) => await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job}/run", new RunJobDto(), Ct))).SessionId);
        async Task<List<RestorePointDto>> PointsAsync(Guid job) => [.. (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderBy(p => p.CreatedUtc)];
        async Task<List<string>> LogAsync(Guid session) => [.. (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{session}/log", Ct))!.Select(l => l.Message)];
        async Task<List<string>> MoveAsync(Guid scaleOutId, Guid from, Guid to)
        {
            var move = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/repositories/{scaleOutId}/moves",
                new StartMovesDto([new ChainMoveDto(jobId, vm1, from, to)]), Ct))).SessionId);
            var lines = await LogAsync(move.Session.Id);
            Assert.True(move.Session.State == "Succeeded", move.Session.Summary + "\n" + string.Join("\n", lines));
            Assert.Contains("1 chain(s) moved", move.Session.Summary, StringComparison.Ordinal);
            return lines;
        }

        async Task VerifyAllAsync(Guid job, Guid repositoryId)
        {
            foreach (var point in await PointsAsync(job))
            {
                Assert.Equal(repositoryId, point.RepositoryId);
                var verify = await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{point.Id}/verify?full=true", null, Ct));
                Assert.True(verify.Ok, string.Join("; ", verify.Problems));
            }
        }

        var proxy = await StartSourceProxyAsync(client, "extent-proxy");
        var stopped = false;
        try
        {
            // Converting Local with an extent on the proxy: the agent creates the directory there.
            var extentPath = Path.Combine(_root, "proxy-extent");
            var added = await client.PostAsJsonAsync($"/api/repositories/{local.Id}/extents",
                new AddExtentDto { Name = "E2", Path = extentPath, ScaleOutName = "Scale", HostProxyId = proxy.Id }, Ct);
            Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync(Ct));
            Assert.True(File.Exists(Path.Combine(extentPath, "repo.json")));
            var repositories = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!;
            var scale = repositories.Single(r => r.Name == "Scale");
            var e2 = repositories.Single(r => r.Name == "E2");
            Assert.Equal((scale.Id, proxy.Id, "Active", "Online"), (e2.ScaleOutId!.Value, e2.HostProxyId!.Value, e2.ExtentState, e2.State));

            // A second extent on the same volume of that proxy is refused (the tests allow it elsewhere), as one overlapping the first.
            var scaleOutOptions = _factory!.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Backdafuckup.Server.ScaleOut.ScaleOutOptions>>().Value;
            scaleOutOptions.AllowSameVolume = false;
            try
            {
                var twice = await client.PostAsJsonAsync($"/api/repositories/{scale.Id}/extents",
                    new AddExtentDto { Name = "E3", Path = Path.Combine(_root, "proxy-extent3"), HostProxyId = proxy.Id }, Ct);
                Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
                Assert.Contains("same volume (proxy ", await twice.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }
            finally
            {
                scaleOutOptions.AllowSameVolume = true;
            }

            var nested = await client.PostAsJsonAsync($"/api/repositories/{scale.Id}/extents",
                new AddExtentDto { Name = "E3", Path = Path.Combine(extentPath, "inner"), HostProxyId = proxy.Id }, Ct);
            Assert.Equal(HttpStatusCode.Conflict, nested.StatusCode);

            // Local has no room left: a new chain goes to the extent on the proxy, by the room the proxy reports (its real
            // volume here, so no reserve is kept).
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/repositories/{scale.Id}/settings", scale.Settings! with { NewChainMinFreePercent = 0 }, Ct)).StatusCode);
            _volumes.Set(Path.Combine(_root, "repo"), 200L << 30, 1L << 20);
            var (vm2, disks2) = _pool.AddVm("vm2", 4 << 20);
            _pool.WriteDisk(disks2[0], 0, RandomNumberGenerator.GetBytes(4 << 20));
            var job = await client.GetFromJsonAsync<JobDto>($"/api/jobs/{jobId}", Ct);
            var other = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Second", ConnectionId = job!.ConnectionId, RepositoryId = scale.Id, RetentionPoints = 7, Schedule = new ScheduleDto("Daily", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(vm2, "vm2")], RetryCount = 0,
            }, Ct));
            var placed = await RunAsync(other.Id);
            Assert.True(placed.Session.State == "Succeeded", placed.Session.Summary + "\n" + string.Join("\n", await LogAsync(placed.Session.Id)));
            await VerifyAllAsync(other.Id, e2.Id);

            // vm1's chain moves to the proxy with its ids (imported there through the repository connection) and back.
            _volumes.Set(Path.Combine(_root, "repo"), 200L << 30, 100L << 30);
            var before = (await PointsAsync(jobId)).Select(p => p.Id).ToList();
            await MoveAsync(scale.Id, local.Id, e2.Id);
            Assert.Equal(before, (await PointsAsync(jobId)).Select(p => p.Id).ToList());
            await VerifyAllAsync(jobId, e2.Id);
            Assert.False(Directory.EnumerateFiles(Path.Combine(_root, "repo", "restore-points"), "manifest.json", SearchOption.AllDirectories).Any());
            Assert.True(Directory.EnumerateFiles(Path.Combine(extentPath, "restore-points"), "manifest.json", SearchOption.AllDirectories).Any());

            var changed = (byte[])image.Clone();
            RandomNumberGenerator.Fill(changed.AsSpan(1 << 20, 64 << 10));
            _pool.WriteDisk(DiskOf(vm1, changed.LongLength), 0, changed);
            Assert.Equal("Succeeded", (await RunAsync(jobId)).Session.State);
            var newest = (await PointsAsync(jobId))[^1];
            Assert.Equal(("Incremental", e2.Id), (newest.Kind, newest.RepositoryId));

            // Between two extents of the proxy, the chain moves on the proxy itself.
            var addedE3 = await client.PostAsJsonAsync($"/api/repositories/{scale.Id}/extents",
                new AddExtentDto { Name = "E3", Path = Path.Combine(_root, "proxy-extent3"), HostProxyId = proxy.Id }, Ct);
            Assert.True(addedE3.IsSuccessStatusCode, await addedE3.Content.ReadAsStringAsync(Ct));
            var e3 = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Name == "E3");
            var onProxy = await MoveAsync(scale.Id, e2.Id, e3.Id);
            Assert.Contains(onProxy, l => l.Contains("The copies run on proxy extent-proxy, which holds both: the data does not pass this server.", StringComparison.Ordinal));
            Assert.Contains(proxy.Log, l => l.StartsWith("Copied the restore point of vm1", StringComparison.Ordinal) && l.Contains(" here: ", StringComparison.Ordinal));
            await VerifyAllAsync(jobId, e3.Id);

            await MoveAsync(scale.Id, e3.Id, local.Id);
            await VerifyAllAsync(jobId, local.Id);

            // The proxy goes away: its extent is offline, and vm2's chain starts anew on Local with a full backup.
            await proxy.StopAsync();
            stopped = true;
            await _factory.Services.GetRequiredService<Backdafuckup.Server.ScaleOut.ScaleOutBalancer>().TickAsync(Ct);
            var offline = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Id == e2.Id);
            Assert.Equal("Offline", offline.State);
            var anew = await RunAsync(other.Id);
            Assert.True(anew.Session.State == "Warning", anew.Session.Summary + "\n" + string.Join("\n", await LogAsync(anew.Session.Id)));
            Assert.Contains(await LogAsync(anew.Session.Id), l => l.Contains("starts a new chain on extent Local of Scale with a full backup", StringComparison.Ordinal));
            Assert.Equal(("Full", local.Id), ((await PointsAsync(other.Id))[^1].Kind, (await PointsAsync(other.Id))[^1].RepositoryId));
        }
        finally
        {
            if (!stopped)
            {
                await proxy.StopAsync();
            }
        }
    }

    [Fact]
    public async Task A_repository_on_a_proxy_becomes_the_first_extent_of_a_scale_out_and_its_chain_continues_there()
    {
        var client = await SignedInClientAsync();
        var proxy = await StartSourceProxyAsync(client, "convert-proxy");
        try
        {
            var onProxy = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "P1", Path = Path.Combine(_root, "convert-on-proxy"), HostProxyId = proxy.Id }, Ct));
            var image = RandomNumberGenerator.GetBytes(4 << 20);
            var first = await BackUpImageAsync(client, "vm-c", image, configureJob: job => job with { RepositoryId = onProxy.Id });

            // P1 becomes extent 1; the new extent is a directory of this server.
            var added = await client.PostAsJsonAsync($"/api/repositories/{onProxy.Id}/extents",
                new AddExtentDto { Name = "S1", Path = Path.Combine(_root, "convert-server"), ScaleOutName = "Mixed" }, Ct);
            Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync(Ct));
            var repositories = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!;
            var mixed = repositories.Single(r => r.Name == "Mixed");
            Assert.Equal((mixed.Id, proxy.Id), (repositories.Single(r => r.Id == onProxy.Id).ScaleOutId!.Value, repositories.Single(r => r.Id == onProxy.Id).HostProxyId!.Value));
            Assert.Null(repositories.Single(r => r.Name == "S1").HostProxyId);

            // The chain stays on P1: the next run is incremental there.
            var session = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{first.JobId}/run", new RunJobDto(), Ct))).SessionId);
            Assert.Equal("Succeeded", session.Session.State);
            var newest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={first.JobId}", Ct))!.OrderBy(p => p.CreatedUtc).Last();
            Assert.Equal(("Incremental", onProxy.Id), (newest.Kind, newest.RepositoryId));
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{newest.Id}/verify?full=true", null, Ct))).Ok);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

}
