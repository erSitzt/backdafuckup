using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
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

            // An active full reads everything anew and supersedes the previous point's reference point as well.
            var activeFull = await RunVsphereJobAsync(client, job.Id, activeFull: true);
            Assert.Contains(activeFull.Log, l => l.Contains("Job started (active full)", StringComparison.Ordinal));
            Assert.Contains(activeFull.Log, l => l.Contains($"Removed the reference point {reference.Id}", StringComparison.Ordinal));
            var newest = Assert.Single(await host.ArtifactsAsync(Ct), a => a.Kind == HyperVArtifact.ReferencePoint);
            Assert.NotEqual(reference.Id, newest.Id);
            var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!;
            Assert.Equal(3, points.Count);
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

            // A VM that is off has no guest to quiesce: the log says so instead of naming VSS in the guest.
            host.NoVss.Remove(vm.Id);
            vm.State = "off";
            var off = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(off.Log, l => l.Contains("db01 is powered off: its recovery checkpoint", StringComparison.Ordinal));
            Assert.DoesNotContain(off.Log, l => l.Contains("quiesced by the Hyper-V backup integration service", StringComparison.Ordinal));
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

            // Restored onto the CSV: the VM becomes a role of the cluster, and what the cluster's check of the role says is logged.
            node1.ClusterRoleWarnings.Add("There were issues while creating the clustered role that may prevent it from starting.");
            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = latest.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app01-copy", TargetHostId = "HV-NODE1",
                DiskStorage = { ["scsi0:0"] = cluster.SharedVolume, ["scsi0:1"] = cluster.SharedVolume },
            });
            Assert.Contains(copy.Log, l => l.Contains("on HV-NODE1 from the backed-up configuration of app01, as a highly available role of cluster hvc", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.Contains("Failover cluster hvc about the role app01-copy: There were issues while creating the clustered role", StringComparison.Ordinal));
            Assert.True(Assert.Single(await node1.VmsAsync(null, Ct), v => v.Name == "app01-copy").Clustered);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_hyperv_restore_point_comes_back_as_a_new_vm_and_in_place_of_the_original_and_a_failed_restore_leaves_nothing()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("app02", 24L << 20, 8L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(2 << 20));
        host.Write(vm.Id, "scsi0:0", 20L << 20, RandomNumberGenerator.GetBytes(512 << 10));
        host.Write(vm.Id, "scsi0:1", 1L << 20, RandomNumberGenerator.GetBytes(1 << 20));
        var backedUp = vm.Disks.Select(d => d.Read(0, (int)d.Size)).ToList();
        var originalBios = vm.BiosGuid!;
        vm.DynamicMemory = (1L << 30, 8L << 30);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [host], "hv01", stop.Token);
        try
        {
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V restore", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(vm.Id).ToString("D"), "app02")], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
            host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(4096)); // after the backup: the restore brings the old content back
            var volume = Path.Combine(_root, "hyperv", "hv01");

            // As a new VM: a folder of its own on the volume, dynamic VHDX files with only the data, new MACs, a new BIOS GUID, started.
            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app02-copy", RegenerateMacs = true, PowerOn = true,
            });
            var copyFolder = Path.Combine(volume, "app02-copy");
            Assert.Contains(copy.Log, l => l.Contains($"Created disk app02-0_00000002.frozen.vhdx as {copyFolder}/Virtual Hard Disks/app02-copy.vhdx (24 MiB, dynamic) on HV01", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.Contains("Created VM 'app02-copy'", StringComparison.Ordinal) && l.Contains($"on HV01 from the backed-up configuration of app02; its files are in {copyFolder}.", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.Contains("The NICs of app02-copy start without a switch: the original VM still exists", StringComparison.Ordinal));
            var copied = host.Vm("app02-copy");
            Assert.Equal(("running", volume), (copied.State, copied.Defined!.Path));
            Assert.NotEqual(originalBios, copied.BiosGuid);
            Assert.Equal((2L << 30, (1L << 30, 8L << 30)), (copied.MemoryBytes, copied.DynamicMemory));
            Assert.Equal([("scsi0:0", $"{copyFolder}/Virtual Hard Disks/app02-copy.vhdx"), ("scsi0:1", $"{copyFolder}/Virtual Hard Disks/app02-copy_1.vhdx")],
                copied.Disks.Select(d => (d.Key, d.Path)));
            Assert.True(copied.Disk("scsi0:0").Read(0, 24 << 20).AsSpan().SequenceEqual(backedUp[0]), "disk 0 of the copy differs");
            Assert.True(copied.Disk("scsi0:1").Read(0, 8 << 20).AsSpan().SequenceEqual(backedUp[1]), "disk 1 of the copy differs");
            Assert.NotEqual(vm.Disk("scsi0:0").DiskId, copied.Disk("scsi0:0").DiskId);
            var copyNic = Assert.Single(copied.Defined.Nics);
            Assert.Equal((null, "LAN"), (copyNic.Mac, copyNic.SwitchName));
            // The guest finds its adapter again (same device id), with its settings such as a static IP address.
            Assert.Equal(Assert.Single(vm.Nics).DeviceId, Assert.Single(copied.Nics).DeviceId);
            Assert.NotNull(copied.Nics[0].DeviceId);
            Assert.Null(Assert.Single(copied.Nics).SwitchName);
            await using (var chain = await Backdafuckup.Vhdx.VhdxChain.OpenFilesAsync(copied.Disk("scsi0:0").Path, Ct))
            {
                Assert.True(chain.AllocatedExtents.Sum(e => e.Length) <= 6L << 20, $"the copy's disk 0 allocates {chain.AllocatedExtents.Sum(e => e.Length)} bytes");
            }

            // Creating the VM fails: the disk files this restore made are deleted again, nothing else is touched.
            host.FailNext[HyperVOps.DefineVm] = new InvalidOperationException("New-VM: the operation failed (out of memory).");
            var failed = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app02-fail" }, "Failed");
            Assert.Contains(failed.Log, l => l.Contains($"Removed the partially restored disks (the folder {Path.Combine(volume, "app02-fail")} stays).", StringComparison.Ordinal));
            Assert.Empty(Directory.GetFiles(Path.Combine(volume, "app02-fail"), "*", SearchOption.AllDirectories));
            Assert.Throws<InvalidOperationException>(() => host.Vm("app02-fail"));

            // The VM is created but the answer is lost: found by its name in the restore's folder, it is removed with the disks.
            host.FailAfterNext[HyperVOps.DefineVm] = new TimeoutException("the answer was lost");
            var lost = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app02-lost" }, "Failed");
            Assert.Contains(lost.Log, l => l.Contains($"Removed the partially restored VM and disks (the folder {Path.Combine(volume, "app02-lost")} stays).", StringComparison.Ordinal));
            Assert.Throws<InvalidOperationException>(() => host.Vm("app02-lost"));
            Assert.Empty(Directory.GetFiles(Path.Combine(volume, "app02-lost"), "*", SearchOption.AllDirectories));

            // To the original place: the original is shut down and renamed; the restored VM gets its name, BIOS GUID, MAC and disk ids.
            var originalMac = Assert.Single(vm.Nics).Mac;
            var back = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.OriginalLocation, ReplaceExisting = true });
            Assert.Contains(back.Log, l => l.Contains("The original VM is renamed to 'app02 (replaced ", StringComparison.Ordinal));
            Assert.StartsWith("app02 (replaced ", vm.Name, StringComparison.Ordinal);
            Assert.Equal("off", vm.State);
            var restored = host.Vm("app02");
            Assert.NotEqual(vm.Id, restored.Id);
            Assert.Equal(originalBios, restored.BiosGuid);
            Assert.Equal(vm.Disk("scsi0:0").DiskId, restored.Disk("scsi0:0").DiskId);
            Assert.Equal((originalMac, "LAN"), (Assert.Single(restored.Nics).Mac, restored.Nics[0].SwitchName));
            Assert.Equal(vm.Nics[0].DeviceId, restored.Nics[0].DeviceId);
            // The inventory knows the restored VM at once (a guest agent in it belongs to it, not to the replaced original).
            var inventory = await client.GetFromJsonAsync<List<InventoryItemDto>>($"/api/connections/{connection.Id}/inventory", Ct);
            Assert.Contains(inventory!, i => i.Kind == "Vm" && i.NativeId.Equals(restored.Id, StringComparison.OrdinalIgnoreCase) && i.Name == "app02");
            Assert.Equal($"{Path.Combine(volume, "app02_1")}/Virtual Hard Disks/app02.vhdx", restored.Disk("scsi0:0").Path);
            Assert.True(restored.Disk("scsi0:0").Read(0, 24 << 20).AsSpan().SequenceEqual(backedUp[0]), "disk 0 of the restored VM differs");
            Assert.False(vm.Disk("scsi0:0").Read(0, 24 << 20).AsSpan().SequenceEqual(backedUp[0]), "the replaced original was written to");

            // The next backup of the job finds the restored VM (it replaced the original) and backs it up in full: its disks are new files.
            var after = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(after.Log, l => l.Contains("Recovery checkpoint of app02 on HV01 created", StringComparison.Ordinal));
            Assert.Contains(after.Log, l => l.Contains("full backup (first backup with resilient change tracking)", StringComparison.Ordinal));
            Assert.Contains($"checkpoint {restored.Id} 2", host.Calls);

            // Nothing a restore created is left open in the ledger.
            await using var db = await _factory!.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Backdafuckup.Server.Data.AppDbContext>>().CreateDbContextAsync(Ct);
            Assert.Empty(db.Artifacts.Where(a => a.Kind.StartsWith("hyperv-") && a.State != Backdafuckup.Core.Operations.ArtifactState.Done).ToList());
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_hyperv_vm_is_rolled_back_in_place_with_what_rct_reports_or_by_comparing_and_the_next_backup_reads_it_in_full()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("app03", 24L << 20, 8L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(2 << 20));
        host.Write(vm.Id, "scsi0:1", 1L << 20, RandomNumberGenerator.GetBytes(1 << 20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [host], "hv01", stop.Token);
        try
        {
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V rollback", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(vm.Id).ToString("D"), "app03")], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var atFirst = vm.Disks.Select(d => d.Read(0, (int)d.Size)).ToList();
            host.Write(vm.Id, "scsi0:0", 4L << 20, RandomNumberGenerator.GetBytes(1 << 20));
            await RunVsphereJobAsync(client, job.Id);
            var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.OrderBy(p => p.CreatedUtc).ToList();
            Assert.Equal(2, points.Count);
            var atSecond = vm.Disks.Select(d => d.Read(0, (int)d.Size)).ToList();

            // After the backup the guest changes two areas of disk 0, one of them to zeros.
            host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(4096));
            host.Write(vm.Id, "scsi0:0", 4L << 20, new byte[64 << 10]);
            var vmId = vm.Id;

            // Rolled back to the newer point: shut down, a safety checkpoint, exactly the two areas written into the file the VM uses
            // after it, change tracking reset, the checkpoint merged, the VM started again. Same VM, nothing else touched.
            var rolled = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = points[1].Id, Mode = RestoreModeDto.OriginalLocation, QuickRollback = true });
            var log = string.Join("\n", rolled.Log);
            Assert.Contains("Quick rollback of app03 on HV01: only what changed since the restore point is written back, under a safety checkpoint.", log, StringComparison.Ordinal);
            Assert.Contains("Shutting down app03 for the rollback.", log, StringComparison.Ordinal);
            Assert.Contains("Safety checkpoint of app03 taken (\"backdafuckup rollback safety checkpoint\")", log, StringComparison.Ordinal);
            Assert.Contains("changed since the restore point (2 area(s)); writing them back.", log, StringComparison.Ordinal);
            Assert.Contains("0 MiB changed since the restore point (0 area(s)); writing them back.", log, StringComparison.Ordinal);
            Assert.Contains("Change tracking was reset: the next backup reads the disks fully.", log, StringComparison.Ordinal);
            Assert.Contains("Safety checkpoint of app03 removed (the rollback merged into its disks)", log, StringComparison.Ordinal);
            Assert.Contains("Starting app03 again.", log, StringComparison.Ordinal);
            Assert.Equal((vmId, "running"), (vm.Id, vm.State));
            Assert.True(vm.Disk("scsi0:0").Read(0, 24 << 20).AsSpan().SequenceEqual(atSecond[0]), "disk 0 is not back at the restore point");
            Assert.True(vm.Disk("scsi0:1").Read(0, 8 << 20).AsSpan().SequenceEqual(atSecond[1]), "disk 1 is not back at the restore point");
            Assert.Empty(vm.Checkpoints);
            Assert.Empty(Directory.GetFiles(vm.Folder, "*.avhdx"));
            Assert.Equal(2, host.Calls.Count(c => c.StartsWith("reset-tracking ", StringComparison.Ordinal)));
            Assert.Throws<InvalidOperationException>(() => host.Vm("app03 (replaced"));

            // What the rollback wrote went past change tracking: the next backup reads the disks in full (with a warning, as after any tracking reset).
            var after = await RunVsphereJobAsync(client, job.Id, "Warning");
            Assert.Contains(after.Log, l => l.Contains("change tracking of", StringComparison.Ordinal) && l.Contains("started over since the last backup", StringComparison.Ordinal));

            // A rollback that fails at the end: the safety checkpoint is applied, the VM is as it was before and stays off.
            host.Write(vm.Id, "scsi0:1", 0, RandomNumberGenerator.GetBytes(8192));
            var before = vm.Disks.Select(d => d.Read(0, (int)d.Size)).ToList();
            host.FailNext[HyperVOps.ResetTracking] = new InvalidOperationException("SetVirtualDiskInformation failed: 5");
            var failed = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = points[1].Id, Mode = RestoreModeDto.OriginalLocation, QuickRollback = true }, "Failed");
            Assert.Contains(failed.Log, l => l.Contains("The rollback failed; app03 is back as it was before it (the safety checkpoint was applied and removed). It was running before: start it again.", StringComparison.Ordinal));
            Assert.Equal("off", vm.State);
            Assert.True(vm.Disk("scsi0:1").Read(0, 8 << 20).AsSpan().SequenceEqual(before[1]), "the failed rollback changed disk 1");
            Assert.Empty(vm.Checkpoints);

            // Back to the first point, whose RCT ids the reset made unknown: the disks are compared with it. The checkpoint stays as asked.
            var compared = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = points[0].Id, Mode = RestoreModeDto.OriginalLocation, QuickRollback = true, KeepSafetySnapshot = true,
            });
            log = string.Join("\n", compared.Log);
            Assert.Contains("since the restore point any more (RCT id rctX:", log, StringComparison.Ordinal);
            Assert.Contains("so its content is compared with the restore point and only what differs is written back.", log, StringComparison.Ordinal);
            Assert.Contains("The safety checkpoint of app03 stays (\"backdafuckup rollback safety checkpoint\")", log, StringComparison.Ordinal);
            Assert.Matches(@"Quick rollback of app03: [0-9.,]+ MiB compared, [0-9.,]+ MiB changed since the restore point, [0-9.,]+ MiB written back", log);
            Assert.True(vm.Disk("scsi0:0").Read(0, 24 << 20).AsSpan().SequenceEqual(atFirst[0]), "disk 0 is not back at the first restore point");
            Assert.True(vm.Disk("scsi0:1").Read(0, 8 << 20).AsSpan().SequenceEqual(atFirst[1]), "disk 1 is not back at the first restore point");
            Assert.Single(vm.Checkpoints);
            Assert.Equal("off", vm.State);

            await using var db = await _factory!.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Backdafuckup.Server.Data.AppDbContext>>().CreateDbContextAsync(Ct);
            Assert.Empty(db.Artifacts.Where(a => a.Kind.StartsWith("hyperv-") && a.State != Backdafuckup.Core.Operations.ArtifactState.Done).ToList());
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
    [Fact]
    public async Task Host_agents_are_pushed_over_smb_to_the_named_node_then_to_the_other_cluster_nodes_and_the_cluster_can_then_be_added()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var program = RandomNumberGenerator.GetBytes(64 << 10);
        Directory.CreateDirectory(Path.Combine(_root, "proxy"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "proxy", ProxySelfUpdate.WindowsProgramName), program, Ct);
        var cluster = new FakeHyperVCluster("hvc", Path.Combine(_root, "hyperv-push"));
        var hosts = new Dictionary<string, FakeHyperVHost>(StringComparer.OrdinalIgnoreCase)
        {
            ["hv-node1.lab.example"] = new("HV-NODE1", Path.Combine(_root, "hyperv-push", "node1"), cluster),
            ["HV-NODE2.lab.example"] = new("HV-NODE2", Path.Combine(_root, "hyperv-push", "node2"), cluster),
        };
        _remote.Reachable.UnionWith(hosts.Keys);
        _remote.Password = "right";

        // Each started service plays the agent: it spends the install token the server left in enroll.json and connects.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = new ConcurrentBag<Task>();
        var pushed = new ConcurrentBag<PushedEnrollment>();
        _remote.OnServiceStarted = (address, service) =>
        {
            Assert.Equal(Backdafuckup.Proxy.Windows.WindowsSetup.ServiceName, service);
            var enrollment = JsonSerializer.Deserialize<PushedEnrollment>(_remote.Files[@"C$\ProgramData\backdafuckup-proxy\enroll.json"], ProxyAgentProtocol.Json)!;
            pushed.Add(enrollment);
            running.Add(RunPushedHostAgentAsync(hosts[address], enrollment, address.StartsWith("hv-node1", StringComparison.OrdinalIgnoreCase) ? "192.0.2.61" : "192.0.2.62", stop.Token));
        };
        try
        {
            // Without a host agent the cluster cannot be added; the refusal names the address.
            using (var refused = await client.PostAsJsonAsync("/api/connections", HyperVConnection("hvc.lab.example"), Ct))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("No host agent answers for hvc.lab.example", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            // A wrong password: nothing is created on the server either.
            var wrong = await Read<WindowsCredentialDto>(client.PostAsJsonAsync("/api/credentials", new SaveWindowsCredentialDto(@"LAB\backup", "wrong", null), Ct));
            var failed = await InstallHostAgentsAsync(client, wrong.Id, "hv-node1.lab.example");
            Assert.Equal("Failed", failed.State);
            Assert.Contains(failed.Log, l => l.StartsWith("Error: hv-node1.lab.example: Host agent installation failed: Logon as LAB\\backup at hv-node1.lab.example:445 failed", StringComparison.Ordinal));
            Assert.DoesNotContain((await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!, p => p.Name.StartsWith("hv-node", StringComparison.Ordinal));

            var credential = await Read<WindowsCredentialDto>(client.PostAsJsonAsync("/api/credentials", new SaveWindowsCredentialDto(@"LAB\backup", "right", "Hyper-V hosts"), Ct));
            var installed = await InstallHostAgentsAsync(client, credential.Id, "hv-node1.lab.example");
            Assert.True(installed.State == "Succeeded", string.Join(Environment.NewLine, installed.Log));
            Assert.Contains(installed.Log, l => l.Contains("The other nodes of hvc without a host agent follow: HV-NODE2.lab.example.", StringComparison.Ordinal));
            Assert.Contains(installed.Log, l => l.Contains("The host agent on HV-NODE2 is connected: Windows 10.0.26100, node of the failover cluster hvc (hvc.lab.example).", StringComparison.Ordinal));
            Assert.Equal(2, _remote.Calls.Count(c => c == @"write C$\Program Files\backdafuckup Proxy\backdafuckup-proxy.exe"));
            Assert.Equal(2, _remote.Calls.Count(c => c == @"write C$\ProgramData\backdafuckup-proxy\enroll.json"));
            Assert.Contains("create backdafuckup-proxy: \"C:\\Program Files\\backdafuckup Proxy\\backdafuckup-proxy.exe\" run", _remote.Calls);
            Assert.Equal(program, _remote.Files[@"C$\Program Files\backdafuckup Proxy\backdafuckup-proxy.exe"]);
            Assert.All(pushed, e => Assert.False(e.PrepareSan));
            var proxies = (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!;
            Assert.Equal(["hv-node1", "hv-node2"], proxies.Where(p => p.Name.StartsWith("hv-node", StringComparison.Ordinal) && p.Online).Select(p => p.Name).Order());

            // Now the cluster is added; asked again, the installation leaves the connected agents alone.
            var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", HyperVConnection("hvc.lab.example"), Ct));
            Assert.Equal("Hyper-V failover cluster", connection.ProductName);
            var connects = _remote.Calls.Count(c => c.StartsWith("connect ", StringComparison.Ordinal));
            var again = await InstallHostAgentsAsync(client, credential.Id, "hvc.lab.example");
            Assert.Equal("Succeeded", again.State);
            Assert.Contains(again.Log, l => l.Contains("(hvc.lab.example) has its host agent connected already", StringComparison.Ordinal));
            Assert.Equal(connects, _remote.Calls.Count(c => c.StartsWith("connect ", StringComparison.Ordinal)));

            // By address: the one agent that reports it; an address every node has (a NAT switch's gateway) names none of them.
            var byAddress = await InstallHostAgentsAsync(client, credential.Id, "192.0.2.62");
            Assert.Contains(byAddress.Log, l => l.Contains("HV-NODE2 (192.0.2.62) has its host agent connected already", StringComparison.Ordinal));
            Assert.Equal(connects, _remote.Calls.Count(c => c.StartsWith("connect ", StringComparison.Ordinal)));
            var shared = await InstallHostAgentsAsync(client, credential.Id, "192.168.250.1");
            Assert.Equal("Failed", shared.State);
            Assert.Contains(shared.Log, l => l.Contains("192.168.250.1 accepts no SMB connection on port 445", StringComparison.Ordinal));

            // A node name the server cannot resolve says so.
            _remote.Unresolvable.Add("hv-node3.lab.example");
            var unresolved = await InstallHostAgentsAsync(client, credential.Id, "hv-node3.lab.example");
            Assert.Contains(unresolved.Log, l => l.Contains("hv-node3.lab.example does not resolve on this server", StringComparison.Ordinal) &&
                                                 l.Contains("add it to the DNS the server uses", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(running);
        }
    }

    private static CreateConnectionDto HyperVConnection(string address) =>
        new() { Kind = "HyperV", DisplayName = "Lab Hyper-V", Address = address, UserName = "LAB\\backup", Password = "secret" };

    private static async Task<(string State, List<string> Log)> InstallHostAgentsAsync(HttpClient client, Guid credentialId, string host)
    {
        var started = await Read<StartedDto>(client.PostAsJsonAsync("/api/agents/install", new InstallAgentsDto(Guid.Empty, [], credentialId, HyperVHosts: [host]), Ct));
        var detail = await WaitForSessionAsync(client, started.SessionId);
        var log = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => $"{l.Severity}: {l.Message}").ToList();
        return (detail.Session.State, log);
    }

    /// <summary>What the pushed agent does at its start: enroll with the token from enroll.json, then run with the Hyper-V module.</summary>
    private async Task RunPushedHostAgentAsync(FakeHyperVHost host, PushedEnrollment enrollment, string address, CancellationToken stop)
    {
        using var http = _factory!.CreateClient();
        var name = host.ComputerName.ToLowerInvariant();
        var key = (await Read<EnrollProxyResponseDto>(http.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(enrollment.ProxyId, enrollment.Token, name), Ct))).AgentKey;
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, enrollment.ProxyId, key),
            new ProxyHostInfo($"{name}.lab.example", null, null, [address, "192.168.250.1"], "test", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, hyperV: host);
        await agent.RunAsync(stop);
    }

    [Fact]
    public async Task A_checkpoint_whose_cleanup_failed_without_a_host_agent_is_removed_as_soon_as_one_connects()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var vm = host.AddVm("app01", 8L << 20);
        var settle = Backdafuckup.Server.Engine.PendingArtifactRetryService.HostAgentSettle;
        Backdafuckup.Server.Engine.PendingArtifactRetryService.HostAgentSettle = TimeSpan.FromMilliseconds(200);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, _, running) = await StartHyperVAsync(client, [host], "hv01.lab.example", stop.Token);
        try
        {
            // A backup that a server restart cut off: its checkpoint stayed, and the cleanup at the start found no host agent.
            var checkpoint = await host.CheckpointAsync(vm.Id, 2, $"{Backdafuckup.HyperV.HyperVArtifactKinds.CheckpointPrefix} {Guid.NewGuid():D}", Ct);
            var dbFactory = _factory!.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Backdafuckup.Server.Data.AppDbContext>>();
            var row = new Backdafuckup.Server.Data.ProviderArtifactEntity
            {
                ConnectionId = connection.Id, Kind = Backdafuckup.HyperV.HyperVArtifactKinds.Checkpoint, NativeId = checkpoint.SnapshotId, NativeRef = vm.Id,
                SessionId = Guid.NewGuid(), State = Backdafuckup.Core.Operations.ArtifactState.Active, Attempts = 1, LastError = "No host agent is connected.",
                CreatedUtc = DateTimeOffset.UtcNow, UpdatedUtc = DateTimeOffset.UtcNow,
            };
            await using (var db = await dbFactory.CreateDbContextAsync(Ct))
            {
                db.Artifacts.Add(row);
                await db.SaveChangesAsync(Ct);
            }

            // The host agent connects again: the checkpoint goes within moments, not at the next periodic retry.
            var agents = _factory.Services.GetRequiredService<Backdafuckup.Server.Proxies.ProxyAgents>();
            await agents.DropAsync(agents.Connected().Single().Id);
            await Until(async () =>
            {
                await using var db = await dbFactory.CreateDbContextAsync(Ct);
                return (await db.Artifacts.FindAsync([row.Id], Ct))!.State == Backdafuckup.Core.Operations.ArtifactState.Done;
            });
            Assert.DoesNotContain(await host.ArtifactsAsync(Ct), a => a.Id == checkpoint.SnapshotId);
        }
        finally
        {
            Backdafuckup.Server.Engine.PendingArtifactRetryService.HostAgentSettle = settle;
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task Disks_an_agent_holds_for_no_session_of_the_server_are_released_when_it_connects_and_a_sessions_disk_survives_a_reconnect()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        var content = RandomNumberGenerator.GetBytes(1 << 20);
        var path = Path.Combine(_root, "hyperv", "hv01", "disk.vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var writer = Backdafuckup.Vhdx.VhdxWriter.Create(Backdafuckup.Vhdx.FileVhdxTarget.Create(path), new Backdafuckup.Vhdx.VhdxCreateOptions(8L << 20, Guid.NewGuid()));
        await using (writer)
        {
            await writer.WriteAsync(0, content, Ct);
            await writer.CompleteAsync(Ct);
        }

        var proxy = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("hv01"), Ct));
        var key = (await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(proxy.Proxy.Id, proxy.InstallToken, "hv01"), Ct))).AgentKey;
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxy.Proxy.Id, key),
            new ProxyHostInfo("hv01.lab.example", null, null, ["10.26.16.97"], "test", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, hyperV: host);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            var agents = _factory.Services.GetRequiredService<Backdafuckup.Server.Proxies.ProxyAgents>();
            await Until(() => Task.FromResult(agents.Connected().Any(p => p.Id == proxy.Proxy.Id)));

            // One disk a session holds, and one of a session the server no longer knows (as after its restart).
            await using var live = await agents.OpenFileAsync(proxy.Proxy.Id, path, null, Ct);
            var stale = await agents.OpenFileAsync(proxy.Proxy.Id, path, null, Ct);
            var (liveHandle, staleHandle) = (live.Location!.Handle, stale.Location!.Handle);
            Assert.True(agents.ForgetHandle(staleHandle));
            Assert.Equal(1, agents.OpenHandles(proxy.Proxy.Id));

            // The connection breaks; at its hello the agent names both, and the server releases the one no session holds.
            await agents.DropAsync(proxy.Proxy.Id);
            await Until(() => Task.FromResult(agent.Device(staleHandle) is null));
            Assert.NotNull(agent.Device(liveHandle));

            // The session's disk is read and released through the new connection.
            await using (var reader = await live.OpenReaderAsync(1, 1, Ct))
            {
                var buffer = new byte[64 << 10];
                await reader.ReadAsync(0, buffer, Ct);
                Assert.True(buffer.AsSpan().SequenceEqual(content.AsSpan(0, buffer.Length)), "the disk read after the reconnect differs");
            }

            await live.DisposeAsync();
            Assert.Null(agent.Device(liveHandle));
            Assert.Equal(0, agents.OpenHandles(proxy.Proxy.Id));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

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
