using System.Collections.Concurrent;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Testing.HyperV;
using Backdafuckup.Testing.Proxy;
using Backdafuckup.Vhdx;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Host agents on Hyper-V hosts (spec 2026-12-13-2014, Task 4): their Hyper-V module and VHDX files through the agent channel.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_hyperv_host_agent_reports_its_host_runs_checkpoints_and_serves_frozen_and_new_vhdx_files()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("hv-node1"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "hv-node1"), Ct));
        var proxyId = created.Proxy.Id;
        var folder = Path.Combine(_root, "hyperv");
        var cluster = new FakeHyperVCluster("hvc", folder);
        var host = new FakeHyperVHost("HV-NODE1", Path.Combine(folder, "node1"), cluster);
        var vm = host.AddVm("app01", 64L << 20, 16L << 20);
        var log = new ConcurrentQueue<string>();
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
            new ProxyHostInfo("hv-node1.lab.example", null, null, ["10.26.16.97"], "0.3.0", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, log.Enqueue, hyperV: host);
        var hosts = _factory.Services.GetRequiredService<IHyperVHosts>();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            // The hello names the host and its cluster: a connection to the cluster name finds this agent.
            await Until(() => Task.FromResult(hosts.Hosts().Any(h => h.ProxyId == proxyId)));
            var reported = hosts.Hosts().Single(h => h.ProxyId == proxyId);
            Assert.Equal("HV-NODE1", reported.Host.ComputerName);
            Assert.True(reported.Host.Answers("hvc.lab.example"));
            Assert.True(reported.Host.Answers("HVC"));
            Assert.True(reported.Host.Answers("hv-node1"));
            Assert.False(reported.Host.Answers("hv-node2.lab.example"));
            Assert.Contains(ProxyAgentProtocol.CapabilityHyperV, (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId).Capabilities);

            var inventory = await hosts.RunAsync(proxyId, new HyperVCommand { Op = HyperVOps.Inventory }, TimeSpan.FromSeconds(30), Ct);
            var described = Assert.Single(inventory.Vms!);
            Assert.Equal(vm.Id, described.Id);
            Assert.Equal(["scsi0:0", "scsi0:1"], described.Disks.Select(d => d.Key));
            Assert.Equal("HV-NODE1", described.OwnerNode);

            // A first backup: checkpoint, read the frozen file through a tunnel, reference point.
            var first = new byte[256 * 1024];
            Random.Shared.NextBytes(first);
            host.Write(vm.Id, "scsi0:0", 3L << 20, first);
            var checkpoint = (await hosts.RunAsync(proxyId, new HyperVCommand { Op = HyperVOps.Checkpoint, VmId = vm.Id, Consistency = 1, Name = "backdafuckup" },
                TimeSpan.FromSeconds(30), Ct)).Checkpoint!;
            Assert.Equal(1, checkpoint.Consistency);
            var frozen = checkpoint.Disks.Single(d => d.Key == "scsi0:0");
            await using (var disk = await hosts.OpenFileAsync(proxyId, frozen.Chain[0], null, Ct))
            {
                Assert.Equal(64L << 20, disk.SizeBytes);
                await using var reader = await disk.OpenReaderAsync(2, 4, Ct);
                var read = new byte[first.Length];
                await reader.ReadAsync(3L << 20, read, Ct);
                Assert.Equal(first, read);
            }

            var reference = (await hosts.RunAsync(proxyId, new HyperVCommand { Op = HyperVOps.ConvertToReferencePoint, SnapshotId = checkpoint.SnapshotId },
                TimeSpan.FromSeconds(30), Ct)).ReferencePoint!;
            Assert.Contains(frozen.RctId, reference.RctIds);
            Assert.Equal(2, reference.RctIds.Count);

            // The next one asks for the changes since that id: only the new write.
            host.Write(vm.Id, "scsi0:0", 10L << 20, new byte[8192]);
            var second = (await hosts.RunAsync(proxyId, new HyperVCommand { Op = HyperVOps.Checkpoint, VmId = vm.Id, Consistency = 1, Name = "backdafuckup" },
                TimeSpan.FromSeconds(30), Ct)).Checkpoint!;
            var changes = (await hosts.RunAsync(proxyId, new HyperVCommand
            {
                Op = HyperVOps.QueryChanges, Path = second.Disks.Single(d => d.Key == "scsi0:0").Chain[0], RctId = frozen.RctId, Length = 64L << 20,
            }, TimeSpan.FromSeconds(30), Ct)).Changes!;
            Assert.False(changes.NoData);
            Assert.Equal([new HyperVRange(10L << 20, 8192)], changes.Ranges);
            var unknown = (await hosts.RunAsync(proxyId, new HyperVCommand
            {
                Op = HyperVOps.QueryChanges, Path = second.Disks.Single(d => d.Key == "scsi0:0").Chain[0], RctId = "rctX:00000000:0000:0000:0000:000000000000:00000001", Length = 64L << 20,
            }, TimeSpan.FromSeconds(30), Ct)).Changes!;
            Assert.True(unknown.NoData);
            await hosts.RunAsync(proxyId, new HyperVCommand { Op = HyperVOps.DestroySnapshot, SnapshotId = second.SnapshotId }, TimeSpan.FromSeconds(30), Ct);
            Assert.False(File.Exists(second.Disks[0].Chain[0]));

            // A failure on the host comes back with its message.
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => hosts.RunAsync(proxyId, new HyperVCommand { Op = HyperVOps.Checkpoint, VmId = "no-such-vm" }, TimeSpan.FromSeconds(30), Ct));
            Assert.Contains("No VM no-such-vm on HV-NODE1", refused.Message, StringComparison.Ordinal);

            // A restore writes a new VHDX through the agent; closing it completes the file, which reads back the same.
            var restored = Path.Combine(folder, "restore", "app01-0.vhdx");
            var diskId = Guid.NewGuid();
            await using (var target = await hosts.OpenFileAsync(proxyId, restored, new VhdxCreateRequest(64L << 20, diskId), Ct))
            {
                await using var writer = await target.OpenWriterAsync(2, 4, Ct);
                await writer.WriteAsync(3L << 20, first, Ct);
                await writer.FlushAsync(Ct);
            }

            await using (var chain = await VhdxChain.OpenFilesAsync(restored, Ct))
            {
                Assert.Equal(diskId, chain.VirtualDiskId);
                Assert.Equal(64L << 20, chain.Capacity);
                var back = new byte[first.Length];
                await chain.ReadAsync(3L << 20, back, Ct);
                Assert.Equal(first, back);
            }

            // Only VHDX files open; an existing file is not overwritten by a new disk.
            await Assert.ThrowsAnyAsync<Exception>(() => hosts.OpenFileAsync(proxyId, Path.Combine(folder, "secrets.txt"), null, Ct));
            await Assert.ThrowsAnyAsync<Exception>(() => hosts.OpenFileAsync(proxyId, restored, new VhdxCreateRequest(64L << 20, Guid.NewGuid()), Ct));

            // The VM from the restored disk.
            var defined = (await hosts.RunAsync(proxyId, new HyperVCommand
            {
                Op = HyperVOps.DefineVm,
                Define = new HyperVVmDefinition("app01-restored", Path.Combine(folder, "restore"), 2, 2, 2L << 30, true, null,
                    [new HyperVDiskDefinition("scsi0:0", "SCSI", 0, 0, restored)], [new HyperVNicDefinition("Network Adapter", null, "LAN", null)], false, null),
            }, TimeSpan.FromSeconds(30), Ct)).VmId!;
            Assert.Equal("app01-restored", host.Vm(defined).Name);
            Assert.Equal(diskId, host.Vm(defined).Disks.Single().DiskId);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }
}
