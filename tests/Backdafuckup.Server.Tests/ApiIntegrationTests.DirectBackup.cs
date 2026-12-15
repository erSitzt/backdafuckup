using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Storage.Remote;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Data movers, stage 3 (spec 2026-11-24-1246): a vSphere VM is backed up on the HotAdd proxy that holds the target
/// repository; the proxy reads, hashes and stores, and no disk data passes the server (no tunnel is opened).
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_vsphere_vm_is_backed_up_on_the_proxy_that_holds_the_repository_without_a_tunnel_to_the_server()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        var (_, vmId, disks) = lab.AddVm("app02", 32L << 20, 8L << 20);
        lab.Write(disks[0], 1L << 20, RandomNumberGenerator.GetBytes(3 << 20));
        lab.Write(disks[1], 0, RandomNumberGenerator.GetBytes(256 << 10));

        // The HotAdd proxy with its repository role: disks it has open are backed up into the repository it holds.
        var proxy = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("proxy01"), Ct));
        var key = (await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(proxy.Proxy.Id, proxy.InstallToken, "proxy01"), Ct))).AgentKey;
        var proxyId = proxy.Proxy.Id;
        var tunnels = 0;
        async Task<WebSocket> ConnectAsync(Uri uri, string bearer, CancellationToken ct)
        {
            if (uri.AbsolutePath.Contains("/tunnel/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref tunnels);
            }

            return await ConnectAgentSocketAsync(uri, bearer, ct);
        }

        ProxyAgentClient? agent = null;
        await using var role = new ProxyRepositoryRole(
            new RepositoryHost(direct: new ProxyDirectDiskBackup(handle => agent?.Device(handle))),
            (session, lane, lanes, ct) => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(proxyId, session, lane, lanes)), key, ct),
            _ => { }) { MaxPause = TimeSpan.FromMilliseconds(300) };
        agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, key),
            new ProxyHostInfo("proxy01.corp.example", lab.ProxySmbiosUuid, null, ["10.26.16.91"], "test", null),
            lab.ProxyDevices, ConnectAsync, _ => { }, repositories: role);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            await WaitAsync(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.SingleOrDefault(p => p.Online));
            var vcenter = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
            {
                Kind = "VSphere", DisplayName = "Lab vCenter", Address = "vcenter.corp.example", UserName = lab.Vcenter.UserName, Password = lab.Vcenter.Password,
            }, Ct));
            var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "On proxy01", Path = Path.Combine(_root, "direct-on-proxy"), HostProxyId = proxyId }, Ct));
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Direct", ConnectionId = vcenter.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(vmId, "app02")], RetryCount = 0,
            }, Ct));

            // Full: hot-added to the proxy that holds the repository, backed up there; nothing read through a tunnel.
            var full = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(full.Log, l => l.Contains("backed up there, into the repository it holds", StringComparison.Ordinal));
            Assert.Equal(2, full.Log.Count(l => l.Contains("backed up on proxy proxy01, into the repository it holds: its data does not pass this server", StringComparison.Ordinal)));
            Assert.Contains(full.Log, l => l.Contains("via hotadd-direct", StringComparison.Ordinal));
            Assert.Equal(0, Volatile.Read(ref tunnels));
            var fullPoint = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
            await AssertRestorePointMatchesAsync(fullPoint, disks);
            Assert.True((await ReadBytesAsync(client, fullPoint.Id))["scsi0:0"] <= 4L << 20);

            // Incremental: only the changes are read, on the proxy, against the previous index it holds.
            lab.Write(disks[0], 20L << 20, RandomNumberGenerator.GetBytes(128 << 10));
            await RunVsphereJobAsync(client, job.Id);
            var latest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            await AssertRestorePointMatchesAsync(latest, disks);
            var incrementalRead = await ReadBytesAsync(client, latest.Id);
            Assert.Equal((1L << 20, 0L), (incrementalRead["scsi0:0"], incrementalRead["scsi0:1"]));
            Assert.Equal(0, Volatile.Read(ref tunnels));
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{latest.Id}/verify?full=true", null, Ct))).Ok);

            // Every hot-added disk detached again and removed from the proxy's kernel; no snapshot left.
            Assert.Empty(lab.Snapshots());
            Assert.Equal(4, lab.ProxyDevices.Deleted.Count);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_job_with_a_fixed_list_of_proxies_reads_its_vsphere_disks_only_through_those()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var (_, vmId, disks) = Vsphere.AddVm("app03", 16L << 20);
        Vsphere.Write(disks[0], 0, RandomNumberGenerator.GetBytes(1 << 20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            var proxies = await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct);
            var proxy01 = proxies!.Single(p => p.Name == "proxy01").Id;
            var proxy02 = (await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("proxy02"), Ct))).Proxy.Id;
            SaveJobDto Job(params Guid[] ids) => new()
            {
                Name = "Fixed proxies", ConnectionId = vcenter.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(vmId, "app03")], RetryCount = 0, ProxyIds = ids,
            };

            Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/jobs", Job(Guid.NewGuid()), Ct)).StatusCode);
            // A JSON null for the schedule or the VMs is a validation problem, not a server error (seen on 2026-12-15).
            foreach (var part in new[] { "schedule", "objects" })
            {
                var body = System.Text.Json.JsonSerializer.SerializeToNode(Job(proxy02), System.Text.Json.JsonSerializerOptions.Web)!.AsObject();
                body[part] = null;
                var nulled = await client.PostAsJsonAsync("/api/jobs", body, Ct);
                Assert.Equal(System.Net.HttpStatusCode.BadRequest, nulled.StatusCode);
                Assert.Contains($"\"{part}\"", await nulled.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            // Only proxy02, which is not connected: the VM fails with the reason; proxy01 is not used.
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", Job(proxy02), Ct));
            Assert.Equal([proxy02], (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!.ProxyIds);
            var refused = await RunVsphereJobAsync(client, job.Id, expected: "Failed");
            Assert.Contains(refused.Log, l => l.Contains("None of the job's backup proxies can read the disks of app03 by HotAdd: none of them is connected.", StringComparison.Ordinal));
            Assert.DoesNotContain(refused.Log, l => l.Contains("hot-added to proxy proxy01", StringComparison.Ordinal));

            // With proxy01 in the list it is used.
            Assert.True((await client.PutAsJsonAsync($"/api/jobs/{job.Id}", Job(proxy02, proxy01), Ct)).IsSuccessStatusCode);
            var done = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(done.Log, l => l.Contains("hot-added to proxy proxy01", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }
}
