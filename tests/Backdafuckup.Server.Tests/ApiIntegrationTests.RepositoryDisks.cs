using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Testing.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Repository disks through the API (spec 2026-11-24-1246, stage 2): off until turned on, scan, dry run, confirmed preparation.</summary>
public sealed partial class ApiIntegrationTests
{
    private const string DiskTarget = "iqn.2000-01.com.example:nas01.default-target.0001";

    [Fact]
    public async Task A_proxy_prepares_a_repository_disk_only_when_allowed_and_confirmed_by_the_LUNs_serial()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("disk-proxy"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "disk-proxy"), Ct));
        var proxyId = created.Proxy.Id;
        var disks = new FakeRepositoryDisks();
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
            new ProxyHostInfo("disk-proxy.corp.example", null, null, ["10.26.16.96"], "0.3.0", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, disks: disks);
        async Task<ProxyDto> Proxy() => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            await Until(async () => (await Proxy()).Online);
            Assert.Contains(ProxyAgentProtocol.CapabilityRepositoryDisks, (await Proxy()).Capabilities);
            Assert.False((await Proxy()).RepositoryDisksEnabled);
            var scan = new ScanProxyDisksDto(DiskTarget, ["192.0.2.8"]);

            // Off by default: not even a login to the target.
            using (var refused = await client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/scan", scan, Ct))
            {
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Contains("may not prepare repository disks", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            Assert.Empty(disks.Scans);
            Assert.True((await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{proxyId}/repository-disks", new SetProxyRepositoryDisksDto(true), Ct))).RepositoryDisksEnabled);

            // The target's LUNs, each with why it cannot be used.
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/scan", new ScanProxyDisksDto("nas01", ["192.0.2.8"]), Ct)).StatusCode);
            var candidates = await Read<List<ProxyDiskCandidateDto>>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/scan", scan, Ct));
            Assert.Equal([null, "it carries a ext4 signature"], candidates.Select(c => c.Refusal));
            var lun = candidates[0];

            // A dry run shows the commands; the real thing needs the serial's last 6 characters.
            var dry = await Read<PrepareProxyDiskResultDto>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks",
                new PrepareProxyDiskDto("nas1", DiskTarget, ["192.0.2.8"], lun.Serial!, lun.SizeBytes, DryRun: true), Ct));
            Assert.True(dry.Succeeded);
            Assert.Contains(dry.Output, l => l.StartsWith("would run: parted", StringComparison.Ordinal));
            Assert.Empty(disks.List());
            using (var unconfirmed = await client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks",
                       new PrepareProxyDiskDto("nas1", DiskTarget, ["192.0.2.8"], lun.Serial!, lun.SizeBytes, DryRun: false, ConfirmSerial: "000000"), Ct))
            {
                Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
                Assert.Contains("type the last 6 characters of its serial", await unconfirmed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            var prepared = await Read<PrepareProxyDiskResultDto>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks",
                new PrepareProxyDiskDto("nas1", DiskTarget, ["192.0.2.8"], lun.Serial!.ToUpperInvariant(), lun.SizeBytes, DryRun: false, ConfirmSerial: "D0E1F2"), Ct));
            Assert.True(prepared.Succeeded, string.Join('\n', prepared.Output));
            Assert.Equal("/srv/backdafuckup/nas1", prepared.Disk?.MountPath);
            Assert.Equal("nas1", Assert.Single((await Proxy()).RepositoryDisks ?? []).Name); // listed at once, without a new hello
            Assert.Equal(("nas1", "6001405aa1b2c3d4e5f6a7b8c9d0e1f2", false), (disks.Prepared[^1].Request.Name, disks.Prepared[^1].Request.Serial, disks.Prepared[^1].DryRun));
            Assert.Equal("nas1", Assert.Single(await client.GetFromJsonAsync<List<ProxyRepositoryDiskDto>>($"/api/proxies/{proxyId}/repository-disks", Ct) ?? []).Name);

            // Turned off again: nothing more is prepared (what is there stays).
            await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{proxyId}/repository-disks", new SetProxyRepositoryDisksDto(false), Ct));
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks",
                new PrepareProxyDiskDto("nas2", DiskTarget, ["192.0.2.8"], lun.Serial!, lun.SizeBytes, DryRun: true), Ct)).StatusCode);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_repository_on_a_disk_with_a_problem_is_offline_with_the_reason_and_the_disk_is_removed_only_without_repositories()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("disk-proxy2"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "disk-proxy2"), Ct));
        var proxyId = created.Proxy.Id;
        var disks = new FakeRepositoryDisks { MountRoot = Path.Combine(_root, "disks") };
        await disks.PrepareAsync(new RepositoryDiskRequest("nas1", ["192.0.2.8"], DiskTarget, "6001405aa1b2c3d4e5f6a7b8c9d0e1f2", 1L << 40), dryRun: false, Ct);
        await using var role = new ProxyRepositoryRole(
            new Backdafuckup.Storage.Remote.RepositoryHost(),
            (session, lane, lanes, ct) => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(proxyId, session, lane, lanes)), enrolled.AgentKey, ct),
            _ => { }) { MaxPause = TimeSpan.FromMilliseconds(300) };
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
            new ProxyHostInfo("disk-proxy2.corp.example", null, null, ["10.26.16.97"], "0.3.0", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, repositories: role, disks: disks);
        async Task<RepositoryDto> Repository(Guid id) => (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Id == id);

        var poll = Backdafuckup.Server.Proxies.ProxyAgents.DiskPollInterval;
        Backdafuckup.Server.Proxies.ProxyAgents.DiskPollInterval = TimeSpan.FromMilliseconds(200);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            await Until(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId).Online);
            await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{proxyId}/repository-disks", new SetProxyRepositoryDisksDto(true), Ct));
            var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "On nas1", Path = Path.Combine(_root, "disks", "nas1", "repo1"), HostProxyId = proxyId }, Ct));
            Assert.Equal("Online", (await Repository(repository.Id)).State);

            // The disk's file system shut down: the repository is offline with the reason (the server asks the proxy every minute).
            disks.SetProblem("nas1", "its file system was shut down after I/O errors");
            await Until(async () => (await Repository(repository.Id)).State == "Offline");
            Assert.Equal("repository disk nas1 on proxy disk-proxy2: its file system was shut down after I/O errors", (await Repository(repository.Id)).LastError);
            disks.SetProblem("nas1", null);
            await Until(async () => (await Repository(repository.Id)).State == "Online");

            // Not removed while a repository lies on it; then a dry run, the name to confirm, and gone.
            using (var refused = await client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/nas1/remove", new RemoveProxyDiskDto(DryRun: true), Ct))
            {
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Contains("Repository On nas1 (", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            Assert.True((await client.DeleteAsync($"/api/repositories/{repository.Id}", Ct)).IsSuccessStatusCode);
            var dry = await Read<PrepareProxyDiskResultDto>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/nas1/remove", new RemoveProxyDiskDto(DryRun: true), Ct));
            Assert.True(dry.Succeeded);
            Assert.Contains("would run: systemctl disable --now …", dry.Output);
            Assert.Single(disks.List());
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/nas1/remove", new RemoveProxyDiskDto(false, "nas"), Ct)).StatusCode);
            var removed = await Read<PrepareProxyDiskResultDto>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/nas1/remove", new RemoveProxyDiskDto(false, "nas1"), Ct));
            Assert.True(removed.Succeeded, string.Join('\n', removed.Output));
            Assert.Empty(disks.List());
            Assert.Empty((await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId).RepositoryDisks ?? []);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/proxies/{proxyId}/repository-disks/nas1/remove", new RemoveProxyDiskDto(true), Ct)).StatusCode);
        }
        finally
        {
            Backdafuckup.Server.Proxies.ProxyAgents.DiskPollInterval = poll;
            await stop.CancelAsync();
            await running;
        }
    }

    private sealed class FakeRepositoryDisks : IRepositoryDisks
    {
        private readonly ConcurrentQueue<ProxyRepositoryDisk> _disks = new();

        public string MountRoot { get; init; } = "/srv/backdafuckup";

        /// <summary>The disk's state as the next list says it.</summary>
        public void SetProblem(string name, string? problem)
        {
            var all = _disks.ToList();
            _disks.Clear();
            foreach (var disk in all)
            {
                _disks.Enqueue(disk.Name == name ? disk with { Problem = problem, Mounted = problem is null } : disk);
            }
        }

        public Task<RepositoryDiskResult> RemoveAsync(string name, bool dryRun, CancellationToken cancellationToken)
        {
            if (dryRun)
            {
                return Task.FromResult(new RepositoryDiskResult(true, ["would run: systemctl disable --now …"], null));
            }

            var all = _disks.ToList();
            _disks.Clear();
            foreach (var disk in all.Where(d => d.Name != name))
            {
                _disks.Enqueue(disk);
            }

            return Task.FromResult(new RepositoryDiskResult(true, [$"Repository disk {name} is removed."], null));
        }

        public ConcurrentQueue<string> Scans { get; } = new();

        public List<(RepositoryDiskRequest Request, bool DryRun)> Prepared { get; } = [];

        public IReadOnlyList<ProxyRepositoryDisk> List() => [.. _disks];

        public Task<IReadOnlyList<ProxyDiskCandidate>> ScanAsync(IReadOnlyList<string> portals, string targetIqn, CancellationToken cancellationToken)
        {
            Scans.Enqueue(targetIqn);
            return Task.FromResult<IReadOnlyList<ProxyDiskCandidate>>(
            [
                new("sdb", "6001405aa1b2c3d4e5f6a7b8c9d0e1f2", 1L << 40, "Storage", null),
                new("sdc", "6001405aa1b2c3d4e5f6a7b8c9d0e1f3", 1L << 40, "Storage", "it carries a ext4 signature"),
            ]);
        }

        public Task<RepositoryDiskResult> PrepareAsync(RepositoryDiskRequest request, bool dryRun, CancellationToken cancellationToken)
        {
            lock (Prepared)
            {
                Prepared.Add((request, dryRun));
            }

            if (dryRun)
            {
                return Task.FromResult(new RepositoryDiskResult(true, ["would run: parted -s -a optimal /dev/sdb mklabel gpt …"], null));
            }

            var disk = new ProxyRepositoryDisk(request.Name, request.Serial, request.TargetIqn, $"{MountRoot}/{request.Name}", "xfs", Guid.NewGuid().ToString(), true, 1L << 40, 1L << 39, null);
            _disks.Enqueue(disk);
            return Task.FromResult(new RepositoryDiskResult(true, ["run: parted …", $"Repository disk {request.Name} is ready."], disk));
        }

        public string? PathRefusal(string path) => null;
    }
}
