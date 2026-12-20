using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Proxy;
using Backdafuckup.Proxy.HyperV;
using Backdafuckup.Server.Data;
using Backdafuckup.Testing.HyperV;
using Backdafuckup.Testing.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Instant recovery on Hyper-V (spec 2026-12-13-2014, Task 8): the server serves the restore point's disks on tunnels, the
/// host agent presents them through its loopback iSCSI target (the fake host's initiator is the library's iSCSI client),
/// the VM runs from them as pass-through disks; the move copies them into VHDX files and swaps them in.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_hyperv_vm_runs_instantly_from_its_restore_point_and_is_moved_to_vhdx_files_or_stopped_and_a_failed_start_leaves_nothing()
    {
        var client = await SignedInClientAsync();
        var volume = Path.Combine(_root, "hyperv", "hv01");
        var host = new FakeHyperVHost("HV01", volume);
        var vm = host.AddVm("web01", 24L << 20, 8L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(2 << 20));
        host.Write(vm.Id, "scsi0:0", 20L << 20, RandomNumberGenerator.GetBytes(512 << 10));
        host.Write(vm.Id, "scsi0:1", 1L << 20, RandomNumberGenerator.GetBytes(1 << 20));
        var backedUp = vm.Disks.Select(d => d.Read(0, (int)d.Size)).ToList();
        var storage = $"HV01|{volume}";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await _factory!.Services.GetRequiredService<Backdafuckup.Server.Agents.AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var agentState = Path.Combine(_root, "hv01-agent");
        var first = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var (running, instant, proxyId, agentKey) = await StartInstantHostAgentAsync(client, host, agentState, first.Token);
        try
        {
            var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
            {
                Kind = "HyperV", DisplayName = "Lab Hyper-V", Address = "hv01", UserName = "LAB\\backup", Password = "secret",
            }, Ct));
            var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V instant", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(vm.Id).ToString("D"), "web01")], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

            // A storage is needed (no NFS, so no datastore): the host's volume here.
            var refused = await client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = connection.Id, HostId = "HV01", Vms = [new InstantRecoveryVmRequestDto(point.Id)],
            }, Ct);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);

            // Start: the disks are presented on the host and the VM runs from them as pass-through disks, its NICs without a switch.
            var started = await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = connection.Id, HostId = "HV01", StorageId = storage, Vms = [new InstantRecoveryVmRequestDto(point.Id, "web01-instant")],
            }, Ct));
            var recovery = await WaitForRecoveryAsync(started.SessionId, InstantRecoveryState.Running);
            Assert.Equal("HV01", recovery.HostName);
            Assert.StartsWith(Path.Combine(volume, "bdfu-ir-"), recovery.RemoteHost, StringComparison.Ordinal);
            var copy = host.Vm("web01-instant");
            Assert.Equal("running", copy.State);
            Assert.All(copy.Disks, d => Assert.NotNull(d.PassThrough));
            Assert.Equal(2, host.Presented.Count);
            Assert.False(copy.Defined!.ConnectNics);
            Assert.False(copy.Defined.Clustered);
            Assert.True(ReadAll(copy.Disk("scsi0:0")).AsSpan().SequenceEqual(backedUp[0]), "disk 0 of the instant VM differs from the restore point");
            Assert.True(ReadAll(copy.Disk("scsi0:1")).AsSpan().SequenceEqual(backedUp[1]), "disk 1 of the instant VM differs from the restore point");
            var written = RandomNumberGenerator.GetBytes(256 << 10);
            copy.Disk("scsi0:0").Write(5L << 20, written);
            await Until(async () => (await client.GetFromJsonAsync<InstantRecoveryDto>($"/api/instant-recoveries/{started.SessionId}", Ct))!.OverlayBytes >= written.Length);
            Assert.Equal(1, instant.Count);
            // The session log is written in the background: its lines may come a moment after the state.
            await Until(async () =>
            {
                var lines = await SessionLogAsync(client, started.SessionId);
                return lines.Any(l => l.Contains("web01-instant: 2 disk(s) presented on HV01", StringComparison.Ordinal))
                       && lines.Any(l => l.Contains("they take no checkpoints, so they are not backed up until they are migrated", StringComparison.Ordinal));
            });

            // The agent restarts: it serves the overlays on the same port again, the host's initiator logs in again, and the server
            // connects the disks to their sources again as soon as the agent is back; what the VM wrote is still there.
            await first.CancelAsync();
            await running;
            await instant.DisposeAsync();
            first.Dispose();
            (running, instant) = await RunInstantHostAgentAsync(host, agentState, proxyId, agentKey, stop.Token);
            await Until(async () => (await SessionLogAsync(client, started.SessionId)).Any(l => l.Contains("The disks of web01-instant read from this server again", StringComparison.Ordinal)));
            var before = backedUp[0].ToArray();
            written.CopyTo(before, 5L << 20);
            Assert.True(ReadAll(copy.Disk("scsi0:0")).AsSpan().SequenceEqual(before), "disk 0 of the instant VM differs after the agent restarted");
            Assert.True(ReadAll(copy.Disk("scsi0:1")).AsSpan().SequenceEqual(backedUp[1]), "disk 1 of the instant VM differs after the agent restarted");
            Assert.Equal("running", copy.State);

            // The move: the disks go into VHDX files in a folder of the VM on the storage while it runs, then it is shut down and started from them.
            (await client.PostAsJsonAsync($"/api/instant-recoveries/{started.SessionId}/migrate", new MigrateInstantRecoveryDto(storage), Ct)).EnsureSuccessStatusCode();
            await WaitForRecoveryAsync(started.SessionId, InstantRecoveryState.Migrated);
            Assert.Equal("running", copy.State);
            Assert.All(copy.Disks, d => Assert.Null(d.PassThrough));
            var moved = Path.Combine(volume, "web01-instant");
            Assert.Equal([$"{moved}/Virtual Hard Disks/web01-instant.vhdx", $"{moved}/Virtual Hard Disks/web01-instant_1.vhdx"], copy.Disks.Select(d => d.Path));
            var expected = backedUp[0].ToArray();
            written.CopyTo(expected, 5L << 20);
            Assert.True(copy.Disk("scsi0:0").Read(0, 24 << 20).AsSpan().SequenceEqual(expected), "disk 0 after the move differs");
            Assert.True(copy.Disk("scsi0:1").Read(0, 8 << 20).AsSpan().SequenceEqual(backedUp[1]), "disk 1 after the move differs");
            Assert.Contains($"shutdown {copy.Id}", host.Calls);
            // Its configuration left the instant recovery's folder for the folder of its files.
            Assert.Equal(moved, copy.Folder);
            Assert.True(File.Exists(FakeHyperVHost.ConfigurationFile(moved, copy.Id)), "the moved VM's configuration is not in its folder");
            Assert.Empty(host.Presented);
            Assert.Equal(0, instant.Count);
            Assert.False(Directory.Exists(recovery.RemoteHost), "the instant recovery's folder is left");
            Assert.Equal("Succeeded", (await WaitForSessionAsync(client, started.SessionId)).Session.State);
            var log = await SessionLogAsync(client, started.SessionId);
            Assert.Contains(log, l => l.Contains($"VM web01-instant now runs from {moved}/Virtual Hard Disks/web01-instant.vhdx", StringComparison.Ordinal));

            // Another one is stopped: the VM goes, its overlays with it.
            var second = await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = connection.Id, HostId = "HV01", StorageId = storage, Vms = [new InstantRecoveryVmRequestDto(point.Id, "web01-try")],
            }, Ct));
            var trying = await WaitForRecoveryAsync(second.SessionId, InstantRecoveryState.Running);
            host.Vm("web01-try").Disk("scsi0:1").Write(0, RandomNumberGenerator.GetBytes(4096));
            // The first logout fails after the VM is removed: the stop tries again (the VM gone already) and ends.
            host.FailNext["instant-detach"] = new InvalidOperationException("Logging out of the target failed: The parameter is incorrect.");
            (await client.PostAsync($"/api/instant-recoveries/{second.SessionId}/stop", null, Ct)).EnsureSuccessStatusCode();
            await WaitForRecoveryAsync(second.SessionId, InstantRecoveryState.Stopped);
            await Until(async () => (await SessionLogAsync(client, second.SessionId)).Any(l => l.Contains("Stopping is held up", StringComparison.Ordinal) && l.Contains("The parameter is incorrect", StringComparison.Ordinal)));
            Assert.Throws<InvalidOperationException>(() => host.Vm("web01-try"));
            Assert.Empty(host.Presented);
            Assert.False(Directory.Exists(trying.RemoteHost), "the stopped instant recovery's folder is left");

            // Creating the VM fails: the presentation the start made ends again, its overlays deleted.
            host.FailNext[HyperVOps.DefineVm] = new InvalidOperationException("New-VM: the operation failed (out of memory).");
            var third = await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = connection.Id, HostId = "HV01", StorageId = storage, Vms = [new InstantRecoveryVmRequestDto(point.Id, "web01-fail")],
            }, Ct));
            var failed = await WaitForRecoveryAsync(third.SessionId, InstantRecoveryState.Failed);
            Assert.Contains("out of memory", failed.Message, StringComparison.Ordinal);
            Assert.Empty(host.Presented);
            Assert.Equal(0, instant.Count);
            Assert.False(Directory.Exists(failed.RemoteHost), "the failed start's folder is left");

            // The VM is created but the answer is lost: found by its name where its configuration is, it is removed too.
            host.FailAfterNext[HyperVOps.DefineVm] = new TimeoutException("the answer was lost");
            var fourth = await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = connection.Id, HostId = "HV01", StorageId = storage, Vms = [new InstantRecoveryVmRequestDto(point.Id, "web01-lost")],
            }, Ct));
            var lost = await WaitForRecoveryAsync(fourth.SessionId, InstantRecoveryState.Failed);
            Assert.Throws<InvalidOperationException>(() => host.Vm("web01-lost"));
            Assert.Empty(host.Presented);
            Assert.False(Directory.Exists(lost.RemoteHost), "the lost start's folder is left");

            await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct);
            Assert.Empty(db.Artifacts.Where(a => a.Kind.StartsWith("hyperv-instant") && a.State != Backdafuckup.Core.Operations.ArtifactState.Done).ToList());
        }
        finally
        {
            await stop.CancelAsync();
            await running;
            await instant.DisposeAsync();
        }
    }

    /// <summary>A disk read in pieces (the iSCSI client reads at most a few hundred KiB at a time).</summary>
    private static byte[] ReadAll(FakeVmDisk disk)
    {
        var content = new byte[disk.Size];
        for (long offset = 0; offset < disk.Size; offset += 256 << 10)
        {
            var length = (int)Math.Min(256 << 10, disk.Size - offset);
            disk.Read(offset, length).CopyTo(content, offset);
        }

        return content;
    }

    /// <summary>A host agent with instant recoveries: it opens the tunnels the server names in its commands.</summary>
    private async Task<(Task Running, InstantRecoveries Instant, Guid ProxyId, string Key)> StartInstantHostAgentAsync(HttpClient client, FakeHyperVHost host, string state, CancellationToken stop)
    {
        var name = host.ComputerName.ToLowerInvariant();
        var proxy = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto(name), Ct));
        var key = (await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(proxy.Proxy.Id, proxy.InstallToken, name), Ct))).AgentKey;
        var (running, instant) = await RunInstantHostAgentAsync(host, state, proxy.Proxy.Id, key, stop);
        return (running, instant, proxy.Proxy.Id, key);
    }

    /// <summary>The agent (again, after a restart: it serves the overlays of its instant recoveries on their ports before it connects).</summary>
    private async Task<(Task Running, InstantRecoveries Instant)> RunInstantHostAgentAsync(FakeHyperVHost host, string state, Guid proxyId, string key, CancellationToken stop)
    {
        var name = host.ComputerName.ToLowerInvariant();
        var server = _factory!.Server.BaseAddress;
        var instant = new InstantRecoveries(host, state,
            async (stream, token, ct) => WebSocketStream.Create(
                await ConnectAgentSocketAsync(new Uri(server, ProxyAgentProtocol.TunnelPath(proxyId, stream)), token, ct), WebSocketMessageType.Binary, TimeSpan.FromSeconds(5)),
            _ => { });
        instant.Resume();
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(server, proxyId, key),
            new ProxyHostInfo($"{name}.lab.example", null, null, ["10.26.16.97"], "test", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, hyperV: host, instant: instant);
        var running = agent.RunAsync(stop);
        var hosts = _factory.Services.GetRequiredService<IHyperVHosts>();
        await Until(() => Task.FromResult(hosts.Hosts().Any(h => h.ProxyId == proxyId)));
        return (running, instant);
    }
}
