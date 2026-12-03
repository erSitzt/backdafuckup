using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Computers;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Proxies;
using Backdafuckup.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Computer agents send their backup data straight to the proxy that holds the repository (spec 2026-12-03-1937): the
/// server keeps the offers, the index and the commit; the chunk records go to the proxy's data port. When the proxy cannot
/// be reached, or the connection fails, the data goes through the server, and the log says why.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_computer_agent_sends_its_chunks_straight_to_the_proxy_that_holds_the_repository()
    {
        var client = await SignedInClientAsync();
        var holder = await StartPeerProxyAsync(client, "direct-repo", ["127.0.0.1"]);
        try
        {
            Assert.Contains(ProxyCapabilities.AgentUpload, (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == holder.Id).Capabilities);
            var system = RandomDisk(12L << 20);
            var data = RandomDisk(3L << 20);
            await using var agent = await ComputerAgentAsync("PC-31", system, data);
            var (job, repository) = await ComputerJobIntoAsync(client, holder.Id, "PC-31");

            var first = await RunComputerJobAsync(client, job);
            Assert.True(first.State == "Succeeded", first.Log);
            Assert.Equal(2, first.Log.Split('\n').Count(l => l.Contains("the agent sends the data directly to proxy direct-repo at 127.0.0.1:", StringComparison.Ordinal)));
            Assert.Equal(0, agent.ChunksThroughServer);
            Assert.Contains(holder.Log, l => l.Contains("Data port: the agent at 127.0.0.1:", StringComparison.Ordinal) && l.Contains("sends its chunks into a lent restore point", StringComparison.Ordinal));
            Assert.Contains(holder.Log, l => l.Contains("the agent upload from 127.0.0.1:", StringComparison.Ordinal) && l.Contains(" chunk(s), ", StringComparison.Ordinal));
            await AssertComputerPointAsync(client, repository, job, agent, system, data);

            // The data path: from the computer through the data port to the proxy, which stores locally; the route through the
            // server, set out first, is gone.
            var (path, _) = await LatestDataPathAsync(client, job);
            var port = Assert.Single(path.Edges, e => e.Transport == "data port" && e.Bytes > 0);
            Assert.Equal("direct-repo", path.Nodes.Single(n => n.Id == port.To).Name);
            Assert.DoesNotContain(path.Edges, e => e.Transport is "repository lane" or "agent-vss");

            // Incremental: two changed chunks travel, directly again.
            RandomNumberGenerator.Fill(system.AsSpan((5 << 20) + 3, 64));
            RandomNumberGenerator.Fill(data.AsSpan(2 << 20, 64));
            var second = await RunComputerJobAsync(client, job);
            Assert.True(second.State == "Succeeded", second.Log);
            Assert.Equal(2, agent.Requests[1].Requested - agent.Requests[1].Audits);
            Assert.Equal(0, agent.ChunksThroughServer);
            await AssertComputerPointAsync(client, repository, job, agent, system, data);
        }
        finally
        {
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task A_computer_agent_that_cannot_reach_the_proxy_or_is_too_old_sends_through_the_server_and_the_log_says_why()
    {
        var client = await SignedInClientAsync();

        // The repository's proxy says it is at 127.0.0.2, where its port does not listen (it listens on 127.0.0.1 only).
        var holder = await StartPeerProxyAsync(client, "far-repo-pc", ["127.0.0.2"]);
        try
        {
            var system = RandomDisk(6L << 20);
            await using (var agent = await ComputerAgentAsync("PC-32", system))
            {
                var (job, repository) = await ComputerJobIntoAsync(client, holder.Id, "PC-32");
                var run = await RunComputerJobAsync(client, job);
                Assert.True(run.State == "Succeeded", run.Log);
                Assert.Contains(run.Log.Split('\n'), l => l.StartsWith("Warning: ", StringComparison.Ordinal) &&
                                                          l.Contains("The agent could not reach proxy far-repo-pc directly (127.0.0.2:", StringComparison.Ordinal) &&
                                                          l.Contains("goes through the backup server.", StringComparison.Ordinal));
                Assert.True(agent.ChunksThroughServer >= 6);
                await AssertComputerPointAsync(client, repository, job, agent, system);
            }

            // An agent that cannot send directly: through the server, said once.
            var other = RandomDisk(3L << 20);
            await using (var old = await ComputerAgentAsync("PC-33", other, sendsDirectly: false))
            {
                var (job, repository) = await ComputerJobIntoAsync(client, holder.Id, "PC-33");
                var run = await RunComputerJobAsync(client, job);
                Assert.True(run.State == "Succeeded", run.Log);
                Assert.Single(run.Log.Split('\n'), l => l.Contains("The backup data goes to proxy far-repo-pc through the backup server, not directly: its agent (test) cannot send to the proxy directly; update it.", StringComparison.Ordinal));
                Assert.Equal(3, old.ChunksThroughServer);
                await AssertComputerPointAsync(client, repository, job, old, other);
            }
        }
        finally
        {
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task A_direct_connection_that_breaks_mid_disk_leaves_the_rest_of_the_run_to_the_server()
    {
        var client = await SignedInClientAsync();

        // The proxy's first address is a relay that cuts the connection after 4 MiB from the agent.
        var holder = await StartPeerProxyAsync(client, "cut-repo", ["127.0.0.3", "127.0.0.1"]);
        try
        {
            var system = RandomDisk(12L << 20);
            var data = RandomDisk(3L << 20);
            await using var agent = await ComputerAgentAsync("PC-34", system, data);
            var (job, repository) = await ComputerJobIntoAsync(client, holder.Id, "PC-34");
            var port = _factory!.Services.GetRequiredService<ProxyAgents>().DataPort(holder.Id, out var why) ?? throw new InvalidOperationException(why);
            var target = int.Parse(port.Endpoints[1].Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);
            await using var relay = new CuttingRelay(IPAddress.Parse("127.0.0.3"), target, new IPEndPoint(IPAddress.Loopback, target), 4L << 20);

            var run = await RunComputerJobAsync(client, job);
            Assert.True(run.State == "Succeeded", run.Log);
            Assert.Contains("the agent sends the data directly to proxy cut-repo at 127.0.0.3:", run.Log, StringComparison.Ordinal);
            Assert.Contains(run.Log.Split('\n'), l => l.StartsWith("Warning: ", StringComparison.Ordinal) &&
                                                      l.Contains("the direct connection to proxy cut-repo at 127.0.0.3:", StringComparison.Ordinal) &&
                                                      l.Contains("the rest goes through the backup server.", StringComparison.Ordinal));
            Assert.True(relay.Cuts >= 1);

            // What the proxy stored before the cut stays; the rest, and the second disk, went through the server.
            Assert.InRange(agent.ChunksThroughServer, 3 + 1, 3 + 12);
            await AssertComputerPointAsync(client, repository, job, agent, system, data);
        }
        finally
        {
            await holder.StopAsync();
        }
    }

    [Fact]
    public void The_proxy_addresses_in_a_subnet_of_the_computer_come_first_and_link_local_ones_are_left_out()
    {
        IReadOnlyList<HostInterface> proxy =
        [
            new("eth0", ["10.26.16.91/24"], 1_000_000_000, DefaultRoute: true),
            new("eth1", ["172.31.14.125/22", "fe80::1/64"], 1_000_000_000, DefaultRoute: false),
            new("eth2", ["169.254.10.2/16"], null, DefaultRoute: false),
        ];
        Assert.Equal(
            ["172.31.14.125:9556", "10.26.16.91:9556"],
            MachineDirectPaths.Order(["10.26.16.91:9556", "172.31.14.125:9556", "[fe80::1]:9556", "169.254.10.2:9556"], proxy, ["172.31.13.40", "fe80::2"]));

        // No shared subnet: the proxy's order.
        Assert.Equal(["10.26.16.91:9556", "172.31.14.125:9556"], MachineDirectPaths.Order(["10.26.16.91:9556", "172.31.14.125:9556"], proxy, ["192.0.2.7"]));
    }

    private static byte[] RandomDisk(long size)
    {
        var disk = new byte[size];
        RandomNumberGenerator.Fill(disk);
        return disk;
    }

    /// <summary>A computer with these disks (disk0, disk1, …) whose agent runs the real agent code.</summary>
    private async Task<FakeComputerAgent> ComputerAgentAsync(string name, byte[] system, byte[]? data = null, bool sendsDirectly = true)
    {
        var http = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var agent = new FakeComputerAgent(_factory.Services, http, Path.Combine(_root, $"{name}-agent.log"), name) { SendsDirectly = sendsDirectly };
        agent.Disks[$"gpt-{Guid.NewGuid():D}"] = system;
        if (data is not null)
        {
            agent.Disks[$"mbr-{RandomNumberGenerator.GetHexString(8, lowercase: true)}"] = data;
        }

        await agent.StartAsync(Ct);
        return agent;
    }

    /// <summary>A computer job of one computer into a repository the proxy holds.</summary>
    private async Task<(Guid Job, Guid Repository)> ComputerJobIntoAsync(HttpClient client, Guid proxyId, string name)
    {
        var computer = await WaitAsync(async () => (await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!.SingleOrDefault(c => c.Name == name && c.Online));
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
            new CreateRepositoryDto { Name = $"On a proxy ({name})", Path = Path.Combine(_root, $"direct-{name}"), HostProxyId = proxyId }, Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = $"Direct {name}", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
        }, Ct));
        return (job.Id, repository.Id);
    }

    private async Task<(string State, string Log)> RunComputerJobAsync(HttpClient client, Guid job)
    {
        var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job}/run", new RunJobDto(), Ct));
        var detail = await WaitForSessionAsync(client, started.SessionId);
        var log = string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => $"{l.Severity}: {l.Message}"));
        return (detail.Session.State, log);
    }

    /// <summary>The job's latest restore point holds the disks byte for byte and verifies in full.</summary>
    private async Task AssertComputerPointAsync(HttpClient client, Guid repository, Guid job, FakeComputerAgent agent, params byte[][] disks)
    {
        var point = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
        var store = await _factory!.Services.GetRequiredService<RepositoryManager>().GetAsync(repository, Ct);
        await using (var reader = await store.OpenRestorePointAsync(point.Id, Ct))
        {
            for (var i = 0; i < disks.Length; i++)
            {
                Assert.Equal(Sha(disks[i]), Sha(await ReadDiskAsync(reader, $"disk{i}")));
            }
        }

        Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{point.Id}/verify?full=true", null, Ct))).Ok);
        Assert.Equal(agent.Disks.Count, disks.Length);
    }

    /// <summary>Forwards connections to <paramref name="target"/> and cuts each after <paramref name="cutAfter"/> bytes from the client.</summary>
    private sealed class CuttingRelay : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly IPEndPoint _target;
        private readonly long _cutAfter;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private int _cuts;

        public CuttingRelay(IPAddress address, int port, IPEndPoint target, long cutAfter)
        {
            _target = target;
            _cutAfter = cutAfter;
            _listener = new TcpListener(address, port);
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public int Cuts => Volatile.Read(ref _cuts);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = RelayAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task RelayAsync(TcpClient client)
        {
            using var _ = client;
            using var target = new TcpClient();
            try
            {
                await target.ConnectAsync(_target, _stop.Token);
                using var cut = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var up = CopyAsync(client.GetStream(), target.GetStream(), _cutAfter, cut.Token);
                var down = CopyAsync(target.GetStream(), client.GetStream(), long.MaxValue, cut.Token);
                if (await Task.WhenAny(up, down) == up && await up)
                {
                    Interlocked.Increment(ref _cuts);
                }

                await cut.CancelAsync();
                client.Client.LingerState = new LingerOption(true, 0);
                target.Client.LingerState = new LingerOption(true, 0);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
            {
            }
        }

        /// <summary>Copies until either side ends; true when it stopped at the limit.</summary>
        private static async Task<bool> CopyAsync(Stream from, Stream to, long limit, CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            long total = 0;
            try
            {
                while (total < limit)
                {
                    var read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - total)), cancellationToken);
                    if (read == 0)
                    {
                        return false;
                    }

                    await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    total += read;
                }

                return true;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                return false;
            }
        }
    }
}
