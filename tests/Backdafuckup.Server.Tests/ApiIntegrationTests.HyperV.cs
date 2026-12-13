using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Core.HyperV;
using Backdafuckup.DataMover;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Testing.HyperV;
using Backdafuckup.Testing.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Hyper-V VMs backed up through the host agents (spec 2026-12-13-2014, Tasks 3 and 5).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_hyperv_vm_is_backed_up_through_its_host_agent_full_then_only_what_rct_reports()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("app01", 32L << 20, 8L << 20);
        host.Write(vm.Id, "scsi0:0", 1L << 20, RandomNumberGenerator.GetBytes(3 << 20));
        host.Write(vm.Id, "scsi0:1", 0, RandomNumberGenerator.GetBytes(256 << 10));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [host], "hv01.lab.example", stop.Token);
        try
        {
            Assert.Equal("HyperV", connection.Kind);
            var vmId = Guid.Parse(vm.Id).ToString("D");
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(vmId, "app01")], RetryCount = 0,
            }, Ct));

            // Full: a crash-consistent recovery checkpoint (no guest processing), only the allocated blocks of the frozen files read.
            var full = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains($"checkpoint {vm.Id} 2", host.Calls);
            Assert.Contains(full.Log, l => l.Contains("Recovery checkpoint of app01 on HV01 created", StringComparison.Ordinal));
            Assert.Contains(full.Log, l => l.Contains("first backup with resilient change tracking", StringComparison.Ordinal));
            Assert.Contains(full.Log, l => l.Contains("turned into reference point", StringComparison.Ordinal));
            Assert.Contains(full.Log, l => l.Contains("Full via vhdx", StringComparison.Ordinal));
            var fullPoint = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
            await AssertHyperVPointAsync(fullPoint, vm);
            var fullRead = await ReadBytesAsync(client, fullPoint.Id);
            Assert.True(fullRead["scsi0:0"] <= 6L << 20, $"full read {fullRead["scsi0:0"]} bytes of disk 0");

            // Incremental: only what RCT reports since the first backup's id.
            host.Write(vm.Id, "scsi0:0", 20L << 20, RandomNumberGenerator.GetBytes(128 << 10));
            await RunVsphereJobAsync(client, job.Id);
            var latest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            await AssertHyperVPointAsync(latest, vm);
            var incrementalRead = await ReadBytesAsync(client, latest.Id);
            Assert.Equal((1L << 20, 0L), (incrementalRead["scsi0:0"], incrementalRead["scsi0:1"]));
            Assert.Contains(host.Calls, c => c.StartsWith("query", StringComparison.Ordinal) && c.EndsWith(" since 00000002", StringComparison.Ordinal));

            // No checkpoint is left, and one reference point: the newest backup's (the first one's was released).
            var artifacts = await host.ArtifactsAsync(Ct);
            Assert.DoesNotContain(artifacts, a => a.Kind == HyperVArtifact.Snapshot);
            var reference = Assert.Single(artifacts, a => a.Kind == HyperVArtifact.ReferencePoint);
            Assert.All(vm.Disks, d => Assert.Contains(d.RctId(3), reference.RctIds!));
            Assert.Contains(host.Calls, c => c.StartsWith("destroy-reference-point", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task Without_our_agent_the_hyperv_integration_service_quiesces_the_checkpoint_and_without_it_the_checkpoint_is_crash_consistent()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("db01", 16L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [host], "HV01", stop.Token);
        try
        {
            // The VM's BIOS GUID is how a guest agent in it is matched to the VM (lower case, as the other platforms write it).
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/connections/{connection.Id}/rescan", null, Ct)).StatusCode);
            var inventory = (await client.GetFromJsonAsync<List<InventoryItemDto>>($"/api/connections/{connection.Id}/inventory", Ct))!;
            Assert.Contains(inventory, i => i is { Kind: "Host", Name: "HV01" });
            var item = Assert.Single(inventory, i => i.Kind == "Vm");
            Assert.Equal(Guid.Parse(vm.Id).ToString("D"), item.NativeId);
            Assert.Equal(Guid.Parse(vm.BiosGuid!).ToString("D"), item.Properties["biosUuid"]);

            // No agent and no credentials to install one: the backup integration service quiesces the checkpoint (VSS in the guest).
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V VSS", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(item.NativeId, "db01")], RetryCount = 0, GuestProcessing = true,
            }, Ct));
            var quiesced = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(quiesced.Log, l => l.Contains("The Hyper-V backup integration service quiesces the checkpoint instead", StringComparison.Ordinal));
            Assert.Contains(quiesced.Log, l => l.Contains("recovery checkpoint quiesced by the Hyper-V backup integration service", StringComparison.Ordinal));
            Assert.Contains($"checkpoint {vm.Id} 1", host.Calls);

            // The guest does not answer VSS: the checkpoint is crash-consistent, with a warning.
            host.NoVss.Add(vm.Id);
            var crash = await RunVsphereJobAsync(client, job.Id, "Warning");
            Assert.Contains(crash.Log, l => l.Contains("Hyper-V could not quiesce the checkpoint (Production checkpoints cannot be created for 'db01'", StringComparison.Ordinal));
            Assert.DoesNotContain(await host.ArtifactsAsync(Ct), a => a.Kind == HyperVArtifact.Snapshot);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_clustered_vm_that_moved_to_another_node_continues_incrementally_and_a_grown_disk_or_lost_change_data_is_read_in_full()
    {
        var client = await SignedInClientAsync();
        var cluster = new FakeHyperVCluster("hvc", Path.Combine(_root, "hyperv-cluster"));
        var node1 = new FakeHyperVHost("HV-NODE1", Path.Combine(_root, "hyperv-cluster", "node1"), cluster);
        var node2 = new FakeHyperVHost("HV-NODE2", Path.Combine(_root, "hyperv-cluster", "node2"), cluster);
        var vm = node1.AddVm("app01", 16L << 20, 8L << 20);
        node1.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [node1, node2], "hvc.lab.example", stop.Token);
        try
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/connections/{connection.Id}/rescan", null, Ct)).StatusCode);
            var inventory = (await client.GetFromJsonAsync<List<InventoryItemDto>>($"/api/connections/{connection.Id}/inventory", Ct))!;
            Assert.Equal(["HV-NODE1", "HV-NODE2"], inventory.Where(i => i.Kind == "Host").Select(i => i.Name).Order());
            Assert.Equal("HV-NODE1", Assert.Single(inventory, i => i.Kind == "Vm").ParentNativeId);
            Assert.Contains(inventory, i => i.Kind == "Storage" && i.Properties["type"] == "csv");

            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Cluster", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(vm.Id).ToString("D"), "app01")], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);

            // A live migration: the next backup runs on the new owner and asks RCT since the last backup (the .rct file moved with the VM).
            cluster.Move(vm.Id, node2);
            node2.Write(vm.Id, "scsi0:0", 8L << 20, RandomNumberGenerator.GetBytes(64 << 10));
            var moved = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(moved.Log, l => l.Contains("Recovery checkpoint of app01 on HV-NODE2 created", StringComparison.Ordinal));
            Assert.Contains(node2.Calls, c => c.StartsWith("query", StringComparison.Ordinal));
            Assert.DoesNotContain(node1.Calls, c => c.StartsWith("query", StringComparison.Ordinal));
            var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!;
            var latest = points.OrderByDescending(p => p.CreatedUtc).First();
            await AssertHyperVPointAsync(latest, vm);
            Assert.Equal((1L << 20, 0L), ((await ReadBytesAsync(client, latest.Id))["scsi0:0"], (await ReadBytesAsync(client, latest.Id))["scsi0:1"]));

            // The first disk grew, the second lost its change data: both are read in full (only their allocated areas).
            vm.Disk("scsi0:0").Grow(24L << 20);
            vm.Disk("scsi0:1").ForgottenBefore = long.MaxValue;
            var full = await RunVsphereJobAsync(client, job.Id, "Warning");
            Assert.Contains(full.Log, l => l.Contains("app01-0_00000004.frozen.vhdx changed its size since the last backup (16 MiB → 24 MiB)", StringComparison.Ordinal));
            Assert.Contains(full.Log, l => l.Contains("Hyper-V has no change tracking data for app01-1_00000004.frozen.vhdx since the last backup any more", StringComparison.Ordinal));
            latest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            await AssertHyperVPointAsync(latest, vm);
            Assert.DoesNotContain((await node1.ArtifactsAsync(Ct)).Concat(await node2.ArtifactsAsync(Ct)), a => a.Kind == HyperVArtifact.Snapshot);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_hyperv_connection_needs_a_host_agent_on_its_host_and_on_every_node_of_its_cluster()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);

        // No agent answers for the address.
        var none = await client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { Kind = "HyperV", DisplayName = "Nobody", Address = "hv09.lab.example", UserName = "LAB\\backup", Password = "x" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("No host agent answers for hv09.lab.example", await none.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // A cluster with an agent on one of its two nodes: the other is named.
        var cluster = new FakeHyperVCluster("hvc", Path.Combine(_root, "hyperv-cluster"));
        var node1 = new FakeHyperVHost("HV-NODE1", Path.Combine(_root, "hyperv-cluster", "node1"), cluster);
        _ = new FakeHyperVHost("HV-NODE2", Path.Combine(_root, "hyperv-cluster", "node2"), cluster);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = await StartHostAgentAsync(client, node1, stop.Token);
        try
        {
            var half = await client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { Kind = "HyperV", DisplayName = "Half", Address = "hvc.lab.example", UserName = "LAB\\backup", Password = "x" }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, half.StatusCode);
            Assert.Contains("the nodes HV-NODE2 have no host agent connected (connected: HV-NODE1)", await half.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

            // There is no certificate to probe.
            var probe = await client.PostAsJsonAsync("/api/connections/probe", new ProbeRequestDto("hvc.lab.example", 445, "HyperV"), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, probe.StatusCode);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    /// <summary>Host agents for the given fake hosts, the Hyper-V connection to <paramref name="address"/>, and a repository.</summary>
    private async Task<(ConnectionDto Connection, RepositoryDto Repository, Task Running)> StartHyperVAsync(HttpClient client, IReadOnlyList<FakeHyperVHost> hosts, string address, CancellationToken stop)
    {
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var running = new List<Task>();
        foreach (var host in hosts)
        {
            running.Add(await StartHostAgentAsync(client, host, stop));
        }

        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
        {
            Kind = "HyperV", DisplayName = "Lab Hyper-V", Address = address, UserName = "LAB\\backup", Password = "secret",
        }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        return (connection, repository, Task.WhenAll(running));
    }

    /// <summary>A host agent (the Windows proxy agent with its Hyper-V module) for a fake host, enrolled and online.</summary>
    private async Task<Task> StartHostAgentAsync(HttpClient client, FakeHyperVHost host, CancellationToken stop)
    {
        var name = host.ComputerName.ToLowerInvariant();
        var proxy = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto(name), Ct));
        var key = (await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(proxy.Proxy.Id, proxy.InstallToken, name), Ct))).AgentKey;
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory!.Server.BaseAddress, proxy.Proxy.Id, key),
            new ProxyHostInfo($"{name}.lab.example", null, null, ["10.26.16.97"], "test", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, hyperV: host);
        var running = agent.RunAsync(stop);
        var hosts = _factory.Services.GetRequiredService<IHyperVHosts>();
        await Until(() => Task.FromResult(hosts.Hosts().Any(h => h.ProxyId == proxy.Proxy.Id)));
        return running;
    }

    /// <summary>Each disk of the restore point equals the fake VM's disk now (nothing wrote since the backup).</summary>
    private async Task AssertHyperVPointAsync(RestorePointDto point, FakeVm vm)
    {
        var repository = await _factory!.Services.GetRequiredService<Backdafuckup.Server.Engine.RepositoryManager>().GetAsync(point.RepositoryId, Ct);
        await using var reader = await repository.OpenRestorePointAsync(point.Id, Ct);
        foreach (var disk in vm.Disks)
        {
            var image = await RestorePointDiskImage.OpenAsync(reader, disk.Key, Ct);
            Assert.Equal(disk.Size, image.Capacity);
            var content = new byte[image.Capacity];
            await image.ReadAsync(0, content, Ct);
            Assert.True(content.AsSpan().SequenceEqual(disk.Read(0, (int)disk.Size)), $"disk {disk.Key} of restore point {point.Id} differs");
        }
    }
}
