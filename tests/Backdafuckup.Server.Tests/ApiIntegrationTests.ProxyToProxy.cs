using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Engine;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Testing.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Data movers, stage 5 (spec 2026-11-24-1246): a vSphere VM's disks hot-added to one proxy are backed up there into the
/// repository another proxy holds, through that proxy's data port; when the reading proxy cannot reach it, the disks go
/// through the server, and the log says why.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_disk_read_on_one_proxy_goes_into_the_repository_of_another_through_its_data_port()
    {
        var client = await SignedInClientAsync();
        var lab = Vsphere;
        var (_, vmId, disks) = lab.AddVm("app04", 32L << 20, 8L << 20);
        lab.Write(disks[0], 1L << 20, RandomNumberGenerator.GetBytes(3 << 20));
        lab.Write(disks[1], 0, RandomNumberGenerator.GetBytes(256 << 10));

        var holder = await StartPeerProxyAsync(client, "repo-proxy", ["127.0.0.1"]);
        var reader = await StartPeerProxyAsync(client, "proxy01", ["10.26.16.91"], hotAdd: true);
        try
        {
            var job = await VsphereJobIntoAsync(client, holder.Id, vmId, "app04");

            // Full: hot-added to proxy01, backed up there, written into repo-proxy's repository through its data port.
            var full = await RunVsphereJobAsync(client, job);
            Assert.Contains(full.Log, l => l.Contains("hot-added to proxy proxy01", StringComparison.Ordinal));
            Assert.Equal(2, full.Log.Count(l => l.Contains(
                "backed up on proxy proxy01, which sends it to proxy repo-proxy directly, into the repository held there: its data does not pass this server", StringComparison.Ordinal)));
            Assert.Contains(holder.Log, l => l.Contains("lane(s) from 127.0.0.1:", StringComparison.Ordinal));
            Assert.Contains(holder.Log, l => l.Contains("Proxy to proxy: a connection writes into restore point", StringComparison.Ordinal));
            var fullPoint = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!);
            await AssertRestorePointMatchesAsync(fullPoint, disks);
            Assert.Equal(0, Volatile.Read(ref _peerTunnels)); // no tunnel to the server is opened for disks that go from proxy to proxy

            // The data path (spec 2026-11-27-1346): read on proxy01, through the data port into the repository on repo-proxy,
            // metadata from proxy01 to the server; nothing through the server.
            var (path, summary) = await LatestDataPathAsync(client, job);
            Assert.True(path.Recording);
            var proxy01 = Assert.Single(path.Nodes, n => n.Kind == DataPathNodeKinds.Proxy && n.Name == "proxy01");
            var repositoryNode = Assert.Single(path.Nodes, n => n.Kind == DataPathNodeKinds.Repository);
            Assert.Equal(("On a proxy (app04)", "on repo-proxy"), (repositoryNode.Name, repositoryNode.Detail));
            var hotAdd = Assert.Single(path.Edges, e => e.To == proxy01.Id && e.Kind == DataPathEdgeKinds.Data);
            Assert.StartsWith("hotadd", hotAdd.Transport, StringComparison.Ordinal);
            var port = Assert.Single(path.Edges, e => e.From == proxy01.Id && e.To == repositoryNode.Id);
            Assert.Equal("data port", port.Transport);
            Assert.True(hotAdd.Bytes >= port.Bytes && port.Bytes > 0 && hotAdd.AverageBytesPerSecond > 0 && hotAdd.ActiveSeconds > 0, $"{hotAdd} {port}");
            Assert.Contains(path.Edges, e => e.Kind == DataPathEdgeKinds.Metadata && e.From == proxy01.Id && e.To == DataPathNode.Server.Id);
            Assert.DoesNotContain(path.Edges, e => e.Transport is "tunnel" or "repository lane");
            Assert.EndsWith("proxy01 › On a proxy (app04)", summary!.Chain, StringComparison.Ordinal);

            // The interfaces of the data port hop (P2): proxy01's toward repo-proxy (no shared subnet: its default route), repo-proxy's
            // toward proxy01; the link use from the 1 GbE both report. HotAdd is local to proxy01: no interface.
            Assert.Equal(new DataPathInterfaceDto("eth0", "10.26.16.91", "10.26.16.0/24", 1_000_000_000), port.FromInterface);
            Assert.Equal(new DataPathInterfaceDto("eth0", "127.0.0.1", "127.0.0.0/24", 1_000_000_000), port.ToInterface);
            Assert.Equal(Math.Round(Math.Min(1, port.AverageBytesPerSecond * 8 / 1e9), 3), port.LinkUse);
            Assert.Null(hotAdd.FromInterface ?? hotAdd.ToInterface);

            // Incremental, with the recording switched off: the same path, without numbers.
            Assert.False((await Read<DataPathSettingsDto>(client.PutAsJsonAsync("/api/settings/data-path", new DataPathSettingsDto(false), Ct))).Recording);
            lab.Write(disks[0], 20L << 20, RandomNumberGenerator.GetBytes(128 << 10));
            try
            {
                await RunVsphereJobAsync(client, job);
            }
            finally
            {
                await client.PutAsJsonAsync("/api/settings/data-path", new DataPathSettingsDto(true), Ct);
            }

            var (quiet, _) = await LatestDataPathAsync(client, job);
            Assert.False(quiet.Recording);
            Assert.Contains(quiet.Edges, e => e.Transport == "data port");
            Assert.All(quiet.Edges, e => Assert.Equal(0, e.Bytes));
            var latest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            await AssertRestorePointMatchesAsync(latest, disks);
            var read = await ReadBytesAsync(client, latest.Id);
            Assert.Equal((1L << 20, 0L), (read["scsi0:0"], read["scsi0:1"]));
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{latest.Id}/verify?full=true", null, Ct))).Ok);
            Assert.Empty(lab.Snapshots());
        }
        finally
        {
            await reader.StopAsync();
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task A_data_port_the_reading_proxy_cannot_reach_leaves_the_disks_to_the_server_for_a_while()
    {
        var client = await SignedInClientAsync();
        var lab = Vsphere;
        var (_, vmId, disks) = lab.AddVm("app05", 16L << 20);
        lab.Write(disks[0], 0, RandomNumberGenerator.GetBytes(1 << 20));

        // The repository's proxy says it is at 127.0.0.2, where its port does not listen (it listens on 127.0.0.1 only).
        var holder = await StartPeerProxyAsync(client, "far-repo", ["127.0.0.2"]);
        var reader = await StartPeerProxyAsync(client, "proxy01", ["10.26.16.91"], hotAdd: true);
        try
        {
            var job = await VsphereJobIntoAsync(client, holder.Id, vmId, "app05");
            var run = await RunVsphereJobAsync(client, job);
            Assert.Contains(run.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) &&
                                          l.Contains("proxy proxy01 cannot send it to proxy far-repo directly: proxy far-repo cannot be reached on its data port from this proxy", StringComparison.Ordinal) &&
                                          l.Contains("127.0.0.2:", StringComparison.Ordinal) &&
                                          l.Contains("It is sent through this server instead; until ", StringComparison.Ordinal));
            await AssertRestorePointMatchesAsync(Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!), disks);
            Assert.True(Volatile.Read(ref _peerTunnels) > 0); // the server read through the tunnel, opened only then

            // The data path shows the route taken: the refused data port is gone, the disk went through the tunnel and the server.
            var (path, _) = await LatestDataPathAsync(client, job);
            Assert.DoesNotContain(path.Edges, e => e.Transport == "data port");
            Assert.DoesNotContain(path.Edges, e => e.Kind == DataPathEdgeKinds.Metadata);
            var tunnel = Assert.Single(path.Edges, e => e.Transport == "tunnel");
            Assert.Equal(DataPathNode.Server.Id, tunnel.To);
            Assert.True(Assert.Single(path.Edges, e => e.Transport == "repository lane").Bytes > 0);

            // The next run does not try again.
            var next = await RunVsphereJobAsync(client, job);
            Assert.Contains(next.Log, l => l.Contains("read on proxy proxy01 and sent through this server to proxy far-repo: it could not reach it at its last try", StringComparison.Ordinal));
            Assert.DoesNotContain(next.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains("cannot send it", StringComparison.Ordinal));
        }
        finally
        {
            await reader.StopAsync();
            await holder.StopAsync();
        }
    }

    /// <summary>The data path of the job's latest session, and its line in the sessions list.</summary>
    private async Task<(DataPathDto Path, DataPathSummaryDto? Summary)> LatestDataPathAsync(HttpClient client, Guid jobId)
    {
        Guid sessionId;
        await using (var db = await _factory!.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Backdafuckup.Server.Data.AppDbContext>>().CreateDbContextAsync(Ct))
        {
            sessionId = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(
                db.Sessions.Where(s => s.JobId == jobId).OrderByDescending(s => s.CreatedUtc).Select(s => s.Id), Ct);
        }

        var path = (await client.GetFromJsonAsync<DataPathDto>($"/api/sessions/{sessionId}/data-path", Ct))!;
        var detail = (await client.GetFromJsonAsync<SessionDetailDto>($"/api/sessions/{sessionId}", Ct))!;
        return (path, detail.Session.Path);
    }

    /// <summary>A vSphere job of one VM into a repository on the proxy.</summary>
    private async Task<Guid> VsphereJobIntoAsync(HttpClient client, Guid proxyId, string vmId, string vmName)
    {
        var vcenter = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
        {
            Kind = "VSphere", DisplayName = "Lab vCenter", Address = "vcenter.corp.example", UserName = Vsphere.Vcenter.UserName, Password = Vsphere.Vcenter.Password,
        }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
            new CreateRepositoryDto { Name = $"On a proxy ({vmName})", Path = Path.Combine(_root, $"peer-{vmName}"), HostProxyId = proxyId }, Ct));
        return (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = $"Peer {vmName}", ConnectionId = vcenter.Id, RepositoryId = repository.Id, RetentionPoints = 7, RetryCount = 0,
            Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"), Objects = [new JobObjectDto(vmId, vmName)],
        }, Ct))).Id;
    }

    /// <summary>
    /// A proxy whose agent runs in this process with its repository role and data port (on 127.0.0.1); with
    /// <paramref name="hotAdd"/> it is the lab's HotAdd proxy VM.
    /// </summary>
    private int _peerTunnels;

    /// <param name="wrapLane">Wraps each lane of its repository connection (to watch what crosses it).</param>
    /// <param name="objectStores">The agent can hold repositories on S3-compatible object storage.</param>
    /// <param name="hyperV">The agent is the host agent of this Hyper-V host as well.</param>
    /// <param name="wrapDirect">Wraps its disk backups on the proxy (to refuse some).</param>
    private async Task<SourceProxy> StartPeerProxyAsync(
        HttpClient client, string name, IReadOnlyList<string> addresses, bool hotAdd = false, Func<System.Net.WebSockets.WebSocket, System.Net.WebSockets.WebSocket>? wrapLane = null,
        bool objectStores = false, Backdafuckup.Testing.HyperV.FakeHyperVHost? hyperV = null, Func<IDirectDiskBackup, IDirectDiskBackup>? wrapDirect = null)
    {
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto(name), Ct));
        var key = (await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, name), Ct))).AgentKey;
        var id = created.Proxy.Id;
        var log = new ConcurrentQueue<string>();
        ProxyAgentClient? agent = null;
        IDirectDiskBackup direct = new ProxyDirectDiskBackup(handle => agent?.Device(handle), log.Enqueue);
        var role = new ProxyRepositoryRole(
            new RepositoryHost(
                log: log.Enqueue, direct: wrapDirect is null ? direct : wrapDirect(direct), connectData: ProxyDataPort.ConnectAsync,
                objectStores: objectStores ? Backdafuckup.Storage.S3.S3ObjectStore.FromArgs : null, objectStoreCache: objectStores ? Path.Combine(_root, $"proxy-{name}-object-stores") : null),
            async (session, lane, lanes, ct) =>
            {
                var socket = await ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(id, session, lane, lanes)), key, ct);
                return wrapLane is null ? socket : wrapLane(socket);
            },
            log.Enqueue,
            host => Task.FromResult(ProxyDataPort.Open(host, log.Enqueue, 0, IPAddress.Loopback))) { MaxPause = TimeSpan.FromMilliseconds(300) };
        agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, id, key),
            new ProxyHostInfo($"{name}.corp.example", hotAdd ? Vsphere.ProxySmbiosUuid : null, null, addresses, "test", null,
                Interfaces: [.. addresses.Select((a, i) => new Core.Proxies.HostInterface($"eth{i}", [$"{a}/24"], 1_000_000_000, DefaultRoute: i == 0))]),
            hotAdd ? Vsphere.ProxyDevices : new FileBlockDevices(),
            async (uri, bearer, ct) =>
            {
                if (uri.AbsolutePath.Contains("/tunnel/", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _peerTunnels);
                }

                return await ConnectAgentSocketAsync(uri, bearer, ct);
            },
            log.Enqueue, repositories: role, hyperV: hyperV);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        var online = await WaitAsync(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.SingleOrDefault(p => p.Id == id && p.Online));
        Assert.Contains(ProxyAgentProtocol.CapabilityProxyToProxy, online.Capabilities);
        return new SourceProxy(id, async () =>
        {
            await stop.CancelAsync();
            await running;
            await role.DisposeAsync();
            stop.Dispose();
        }, log);
    }
}
