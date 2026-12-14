using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Repository;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Engine;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Testing.HyperV;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Hyper-V VMs into a repository on a proxy (spec 2026-12-13-2014, Task 5): the VM's host agent reads the checkpoint's
/// frozen VHDX files itself, into the repository it holds or through the data port of the proxy that holds it; when it
/// cannot, the server reads them through it, and the log says why. Several VMs of one host at once.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_hyperv_host_agent_that_holds_the_repository_backs_up_the_checkpoint_files_itself_full_then_only_what_rct_reports()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("app01", 32L << 20, 8L << 20);
        host.Write(vm.Id, "scsi0:0", 1L << 20, RandomNumberGenerator.GetBytes(3 << 20));
        host.Write(vm.Id, "scsi0:1", 0, RandomNumberGenerator.GetBytes(256 << 10));
        var agent = await StartHostAgentWithRepositoriesAsync(client, host, ["127.0.0.1"]);
        try
        {
            var connection = await HyperVConnectionAsync(client, host);
            var repository = await RepositoryOnAsync(client, "On HV01", agent.Id);
            var job = await HyperVJobAsync(client, connection.Id, repository.Id, [vm]);

            // Full: the host agent reads the frozen files and writes into its own repository; nothing goes through a tunnel.
            var full = await RunVsphereJobAsync(client, job);
            Assert.Equal(2, full.Log.Count(l => l.Contains("is read on HV01 by its host agent (proxy hv01) itself, into the repository it holds.", StringComparison.Ordinal)));
            Assert.Equal(2, full.Log.Count(l => l.Contains(
                "backed up on proxy hv01, which reads it from the checkpoint's files on its Hyper-V host itself, into the repository it holds: its data does not pass this server.",
                StringComparison.Ordinal)));
            Assert.Equal(2, full.Log.Count(l => l.Contains("Full via vhdx-direct", StringComparison.Ordinal)));
            Assert.Contains(agent.Log, l => l.StartsWith("Backing up disk scsi0:0 from ", StringComparison.Ordinal) && l.Contains(".frozen.vhdx on host HV01 (", StringComparison.Ordinal));
            Assert.Equal(0, Volatile.Read(ref _peerTunnels));
            var fullPoint = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!);
            await AssertHyperVPointAsync(fullPoint, vm);
            Assert.True((await ReadBytesAsync(client, fullPoint.Id))["scsi0:0"] <= 6L << 20);

            // The data path: from the host's files to the host agent, stored there; nothing through the server.
            var (path, _) = await LatestDataPathAsync(client, job);
            var hv01 = Assert.Single(path.Nodes, n => n.Kind == DataPathNodeKinds.Proxy && n.Name == "hv01");
            Assert.Contains(path.Edges, e => e.To == hv01.Id && e.Kind == DataPathEdgeKinds.Data && e.Transport == "vhdx-direct");
            Assert.DoesNotContain(path.Edges, e => e.Transport is "tunnel" or "repository lane" or "data port");

            // Incremental: only what RCT reports since the full, read on the host as well.
            host.Write(vm.Id, "scsi0:0", 20L << 20, RandomNumberGenerator.GetBytes(128 << 10));
            var incremental = await RunVsphereJobAsync(client, job);
            Assert.Equal(2, incremental.Log.Count(l => l.Contains("Cbt via vhdx-direct", StringComparison.Ordinal)));
            Assert.Contains(host.Calls, c => c.StartsWith("query", StringComparison.Ordinal) && c.EndsWith(" since 00000002", StringComparison.Ordinal));
            var latest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            await AssertHyperVPointAsync(latest, vm);
            var read = await ReadBytesAsync(client, latest.Id);
            Assert.Equal((1L << 20, 0L), (read["scsi0:0"], read["scsi0:1"]));
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{latest.Id}/verify?full=true", null, Ct))).Ok);
            Assert.Equal(0, Volatile.Read(ref _peerTunnels));

            // One reference point (the newest backup's), no checkpoint left.
            var artifacts = await host.ArtifactsAsync(Ct);
            Assert.DoesNotContain(artifacts, a => a.Kind == HyperVArtifact.Snapshot);
            Assert.Single(artifacts, a => a.Kind == HyperVArtifact.ReferencePoint);
        }
        finally
        {
            await agent.StopAsync();
        }
    }

    [Fact]
    public async Task A_hyperv_host_agent_sends_the_checkpoint_files_to_the_proxy_that_holds_the_repository_through_its_data_port()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("app01", 32L << 20, 8L << 20);
        host.Write(vm.Id, "scsi0:0", 1L << 20, RandomNumberGenerator.GetBytes(3 << 20));
        host.Write(vm.Id, "scsi0:1", 0, RandomNumberGenerator.GetBytes(256 << 10));
        var holder = await StartPeerProxyAsync(client, "repo-proxy", ["127.0.0.1"]);
        var agent = await StartHostAgentWithRepositoriesAsync(client, host, ["192.0.2.21"]);
        try
        {
            var connection = await HyperVConnectionAsync(client, host);
            var repository = await RepositoryOnAsync(client, "On repo-proxy", holder.Id);
            var job = await HyperVJobAsync(client, connection.Id, repository.Id, [vm]);

            var full = await RunVsphereJobAsync(client, job);
            Assert.Equal(2, full.Log.Count(l => l.Contains("is read on HV01 by its host agent (proxy hv01) itself, for the repository on another proxy.", StringComparison.Ordinal)));
            Assert.Equal(2, full.Log.Count(l => l.Contains(
                "backed up on proxy hv01, which sends it to proxy repo-proxy directly, into the repository held there: its data does not pass this server", StringComparison.Ordinal)));
            Assert.Contains(agent.Log, l => l.StartsWith("Backing up disk scsi0:0 from ", StringComparison.Ordinal) && l.Contains("on host HV01 (", StringComparison.Ordinal));
            Assert.Contains(holder.Log, l => l.Contains("Proxy to proxy: a connection writes into restore point", StringComparison.Ordinal));
            Assert.Equal(0, Volatile.Read(ref _peerTunnels));
            await AssertHyperVPointAsync(Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!), vm);

            // The data path: read on hv01, through the data port into the repository on repo-proxy.
            var (path, _) = await LatestDataPathAsync(client, job);
            var hv01 = Assert.Single(path.Nodes, n => n.Kind == DataPathNodeKinds.Proxy && n.Name == "hv01");
            Assert.Contains(path.Edges, e => e.To == hv01.Id && e.Kind == DataPathEdgeKinds.Data && e.Transport == "vhdx");
            Assert.Contains(path.Edges, e => e.From == hv01.Id && e.Transport == "data port" && e.Bytes > 0);
            Assert.DoesNotContain(path.Edges, e => e.Transport is "tunnel" or "repository lane");

            host.Write(vm.Id, "scsi0:0", 20L << 20, RandomNumberGenerator.GetBytes(128 << 10));
            var incremental = await RunVsphereJobAsync(client, job);
            Assert.Equal(2, incremental.Log.Count(l => l.Contains("which sends it to proxy repo-proxy directly", StringComparison.Ordinal)));
            var latest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            await AssertHyperVPointAsync(latest, vm);
            var read = await ReadBytesAsync(client, latest.Id);
            Assert.Equal((1L << 20, 0L), (read["scsi0:0"], read["scsi0:1"]));
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{latest.Id}/verify?full=true", null, Ct))).Ok);
            Assert.Equal(0, Volatile.Read(ref _peerTunnels));
        }
        finally
        {
            await agent.StopAsync();
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task When_the_host_agent_cannot_read_or_send_the_checkpoint_files_itself_the_server_reads_them_through_it_and_says_why()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("app01", 16L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));

        // The repository's proxy says it is at 127.0.0.2, where its port does not listen (it listens on 127.0.0.1 only).
        var far = await StartPeerProxyAsync(client, "far-repo", ["127.0.0.2"]);
        var refuse = new StrongBox<bool>(true);
        var agent = await StartHostAgentWithRepositoriesAsync(client, host, ["127.0.0.1"], direct => new RefusingVhdx(direct, refuse));
        try
        {
            var connection = await HyperVConnectionAsync(client, host);

            // The host agent holds the repository but refuses to read the files itself: the server reads them through it.
            var own = await HyperVJobAsync(client, connection.Id, (await RepositoryOnAsync(client, "On HV01", agent.Id)).Id, [vm]);
            var refused = await RunVsphereJobAsync(client, own);
            Assert.Contains(refused.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) &&
                                              l.Contains("proxy hv01 cannot read it itself: The frozen file ", StringComparison.Ordinal) &&
                                              l.Contains("It is read by this server instead, and its data passes this server.", StringComparison.Ordinal));
            Assert.Contains(refused.Log, l => l.Contains("Full via vhdx", StringComparison.Ordinal));
            await AssertHyperVPointAsync(Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={own}", Ct))!), vm);
            Assert.True(Volatile.Read(ref _peerTunnels) > 0); // the server read through the tunnel, opened only then

            // The next run reads on the host again (a refusal of the holder is not remembered), and only the changes.
            refuse.Value = false;
            host.Write(vm.Id, "scsi0:0", 4L << 20, RandomNumberGenerator.GetBytes(64 << 10));
            var again = await RunVsphereJobAsync(client, own);
            Assert.Contains(again.Log, l => l.Contains("Cbt via vhdx-direct", StringComparison.Ordinal));
            await AssertHyperVPointAsync((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={own}", Ct))!.OrderByDescending(p => p.CreatedUtc).First(), vm);

            // The proxy that holds the repository cannot be reached from the host agent: through the server, and not tried again for a while.
            var toFar = await HyperVJobAsync(client, connection.Id, (await RepositoryOnAsync(client, "On far-repo", far.Id)).Id, [vm]);
            var unreachable = await RunVsphereJobAsync(client, toFar);
            Assert.Contains(unreachable.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) &&
                                                  l.Contains("proxy hv01 cannot send it to proxy far-repo directly: proxy far-repo cannot be reached on its data port from this proxy", StringComparison.Ordinal) &&
                                                  l.Contains("127.0.0.2:", StringComparison.Ordinal) &&
                                                  l.Contains("It is sent through this server instead; until ", StringComparison.Ordinal));
            await AssertHyperVPointAsync(Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={toFar}", Ct))!), vm);
            var (path, _) = await LatestDataPathAsync(client, toFar);
            Assert.DoesNotContain(path.Edges, e => e.Transport == "data port");
            Assert.Contains(path.Edges, e => e.Transport == "tunnel" && e.To == DataPathNode.Server.Id);

            var next = await RunVsphereJobAsync(client, toFar);
            Assert.Contains(next.Log, l => l.Contains("read on proxy hv01 and sent through this server to proxy far-repo: it could not reach it at its last try", StringComparison.Ordinal));
            await AssertHyperVPointAsync((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={toFar}", Ct))!.OrderByDescending(p => p.CreatedUtc).First(), vm);
        }
        finally
        {
            await agent.StopAsync();
            await far.StopAsync();
        }
    }

    [Fact]
    public async Task A_host_agent_without_the_direct_vhdx_capability_has_its_files_read_by_the_server_for_a_repository_on_a_proxy()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV02", Path.Combine(_root, "hyperv", "hv02"));
        var vm = host.AddVm("app02", 16L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));
        var holder = await StartPeerProxyAsync(client, "repo-proxy", ["127.0.0.1"]);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // A host agent without a repository role (as an older version): it serves its files to the server only.
        var running = await StartHostAgentAsync(client, host, stop.Token);
        try
        {
            var proxies = (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!;
            Assert.DoesNotContain(ProxyAgentProtocol.CapabilityHyperVVhdx, Assert.Single(proxies, p => p.Name == "hv02").Capabilities);
            var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
            {
                Kind = "HyperV", DisplayName = "HV02", Address = "hv02.lab.example", UserName = "LAB\\backup", Password = "secret",
            }, Ct));
            var job = await HyperVJobAsync(client, connection.Id, (await RepositoryOnAsync(client, "On repo-proxy", holder.Id)).Id, [vm]);
            var run = await RunVsphereJobAsync(client, job);
            Assert.Contains(run.Log, l => l.Contains(
                "the host agent on HV02 (proxy hv02) cannot read its VHDX files into a repository itself (its agent does not offer hyperv-vhdx-v1; an older version?): this server reads ",
                StringComparison.Ordinal) && l.Contains("its data passes this server", StringComparison.Ordinal));
            Assert.Contains(run.Log, l => l.Contains("Full via vhdx", StringComparison.Ordinal));
            Assert.DoesNotContain(run.Log, l => l.Contains("vhdx-direct", StringComparison.Ordinal));
            await AssertHyperVPointAsync(Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!), vm);
            Assert.DoesNotContain(await host.ArtifactsAsync(Ct), a => a.Kind == HyperVArtifact.Snapshot);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task Several_vms_of_one_hyperv_host_are_backed_up_at_once_through_the_server_and_by_the_host_agent_itself()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01")) { Latency = TimeSpan.FromMilliseconds(300) };
        var vms = new[] { host.AddVm("app01", 16L << 20, 8L << 20), host.AddVm("app02", 16L << 20), host.AddVm("app03", 24L << 20) };
        foreach (var vm in vms)
        {
            host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(2 << 20));
        }

        var agent = await StartHostAgentWithRepositoriesAsync(client, host, ["127.0.0.1"]);
        try
        {
            var connection = await HyperVConnectionAsync(client, host);
            var local = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo-hv-parallel") }, Ct));
            var throughServer = await HyperVJobAsync(client, connection.Id, local.Id, vms, parallel: 3);
            var onHost = await HyperVJobAsync(client, connection.Id, (await RepositoryOnAsync(client, "On HV01", agent.Id)).Id, vms, parallel: 3);

            foreach (var (job, transport) in new[] { (throughServer, "vhdx"), (onHost, "vhdx-direct") })
            {
                // Full, then incremental: the three VMs' checkpoints, change queries and conversions overlap on the host.
                var full = await RunVsphereJobAsync(client, job);
                Assert.Equal(4, full.Log.Count(l => l.Contains($"Full via {transport}:", StringComparison.Ordinal)));
                foreach (var vm in vms)
                {
                    host.Write(vm.Id, "scsi0:0", 8L << 20, RandomNumberGenerator.GetBytes(64 << 10));
                }

                var incremental = await RunVsphereJobAsync(client, job);
                Assert.Equal(4, incremental.Log.Count(l => l.Contains($"Cbt via {transport}:", StringComparison.Ordinal)));
                var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!;
                Assert.Equal(6, points.Count);
                foreach (var vm in vms)
                {
                    var latest = points.Where(p => p.VmName == vm.Name).OrderByDescending(p => p.CreatedUtc).First();
                    await AssertHyperVPointAsync(latest, vm);
                    Assert.Equal(1L << 20, (await ReadBytesAsync(client, latest.Id))["scsi0:0"]);
                }
            }

            Assert.True(host.MostAtOnce >= 2, $"at most {host.MostAtOnce} host operation(s) at once");

            // Each VM keeps one reference point per job (its newest restore point's); no checkpoint is left.
            var artifacts = await host.ArtifactsAsync(Ct);
            Assert.DoesNotContain(artifacts, a => a.Kind == HyperVArtifact.Snapshot);
            Assert.All(vms, vm => Assert.Equal(2, artifacts.Count(a => a.Kind == HyperVArtifact.ReferencePoint && a.VmId == vm.Id)));
        }
        finally
        {
            await agent.StopAsync();
        }
    }

    /// <summary>A host agent (<see cref="StartPeerProxyAsync"/>) of a fake host with its repository role and data port.</summary>
    private async Task<SourceProxy> StartHostAgentWithRepositoriesAsync(
        HttpClient client, FakeHyperVHost host, IReadOnlyList<string> addresses, Func<IDirectDiskBackup, IDirectDiskBackup>? wrapDirect = null)
    {
        var agent = await StartPeerProxyAsync(client, host.ComputerName.ToLowerInvariant(), addresses, hyperV: host, wrapDirect: wrapDirect);
        var hosts = _factory!.Services.GetRequiredService<IHyperVHosts>();
        await Until(() => Task.FromResult(hosts.Hosts().Any(h => h.ProxyId == agent.Id)));
        var online = (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == agent.Id);
        Assert.Contains(ProxyAgentProtocol.CapabilityHyperVVhdx, online.Capabilities);
        return agent;
    }

    private async Task<ConnectionDto> HyperVConnectionAsync(HttpClient client, FakeHyperVHost host) =>
        await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
        {
            Kind = "HyperV", DisplayName = host.ComputerName, Address = host.ComputerName, UserName = "LAB\\backup", Password = "secret",
        }, Ct));

    private async Task<RepositoryDto> RepositoryOnAsync(HttpClient client, string name, Guid proxyId) =>
        await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
            new CreateRepositoryDto { Name = name, Path = Path.Combine(_root, $"repo-{Guid.NewGuid():N}"), HostProxyId = proxyId }, Ct));

    private async Task<Guid> HyperVJobAsync(HttpClient client, Guid connectionId, Guid repositoryId, IReadOnlyList<FakeVm> vms, int parallel = 2) =>
        (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = $"Hyper-V {Guid.NewGuid():N}", ConnectionId = connectionId, RepositoryId = repositoryId, RetentionPoints = 7, RetryCount = 0, MaxParallelVms = parallel,
            Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"), Objects = [.. vms.Select(v => new JobObjectDto(Guid.Parse(v.Id).ToString("D"), v.Name))],
        }, Ct))).Id;

    /// <summary>Refuses to read Hyper-V files itself while <paramref name="refuse"/> is set, as an agent that cannot open them.</summary>
    private sealed class RefusingVhdx(IDirectDiskBackup inner, StrongBox<bool> refuse) : IDirectDiskBackup
    {
        public bool ReadsSources => inner.ReadsSources;

        public Task<ReadOnlyMemory<byte>> BackupAsync(
            DirectDiskRequest request, ReadOnlyMemory<byte> changes, IBackupRepository repository, IRepositoryWriter writer, IProgress<string> progress, CancellationToken cancellationToken) =>
            refuse.Value && request.Source is { Kind: DirectSourceKinds.HyperVVhdx } source
                ? throw new DirectSourceUnavailableException($"The frozen file {source.Path} of disk {request.DiskKey} cannot be read on {source.Where}: access denied.")
                : inner.BackupAsync(request, changes, repository, writer, progress, cancellationToken);
    }
}
