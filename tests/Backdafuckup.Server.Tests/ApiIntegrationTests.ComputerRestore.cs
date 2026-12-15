using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.InstantRecovery;
using Backdafuckup.Testing;
using Backdafuckup.Testing.HyperV;
using Backdafuckup.Xen.Xapi;
using DiscUtils.Ntfs;
using DiscUtils.Registry;
using DiscUtils.Streams;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>A physical computer restored as a new VM (P2V): the VM from its facts, its Windows adapted to the VM's controller.</summary>
public sealed partial class ApiIntegrationTests
{
    private const string WindowsDiskKey = "gpt-6f1d2c3b-0000-4000-8000-0000000000c1";

    [Fact]
    public async Task A_computer_comes_back_as_a_vsphere_vm_whose_windows_starts_the_drivers_of_its_controller()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            // A Windows PC whose SYSTEM hive starts no driver of a virtual controller at boot (it had NVMe).
            var (disk, offset, length) = WindowsDisk(ahciStart: 3);
            var agentHttp = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "p2v-agent.log"));
            agent.Disks[WindowsDiskKey] = disk;
            agent.Partitions[WindowsDiskKey] =
            [
                new MachinePartition
                {
                    Number = 1, Offset = offset, Length = length, Type = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Volume = new MachineVolume { Path = @"\\?\Volume{00000000-0000-0000-0000-0000000000c1}\", MountPoints = [@"C:\"], FileSystem = "NTFS", IsSystem = true },
                },
                // An EFI system partition an agent before 2026-12-15 read with the FAT bitmap from the volume's start.
                new MachinePartition
                {
                    Number = 2, Offset = 0, Length = 0, Type = "C12A7328-F81F-11D2-BA4B-00A0C93EC93B",
                    Volume = new MachineVolume { Path = @"\\?\Volume{00000000-0000-0000-0000-0000000000e1}\", Label = "SYSTEM", FileSystem = "FAT32" },
                },
            ];
            await agent.StartAsync(Ct);
            var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
            var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "PC to VM", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

            // Only as a new VM into XCP-ng or vSphere.
            using (var back = await client.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.OriginalLocation }, Ct))
            {
                Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
                Assert.Contains("is a physical computer", await back.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            var restored = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, TargetConnectionId = vcenter.Id, VmName = "pc-07-vm",
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
                DiskStorage = new() { ["disk0"] = lab.Datastore.Value }, NetworkMap = new() { ["0"] = lab.Network.Value },
            }, "Warning");
            var restoredLog = string.Join("\n", restored.Log);

            // The data path of the restore: from the repository through the server to the vCenter, with the bytes written.
            Guid restoreSession;
            await using (var db = await _factory!.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Backdafuckup.Server.Data.AppDbContext>>().CreateDbContextAsync(Ct))
            {
                restoreSession = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(
                    db.Sessions.Where(s => s.Kind == SessionKind.Restore).OrderByDescending(s => s.CreatedUtc).Select(s => s.Id), Ct);
            }

            var path = (await client.GetFromJsonAsync<DataPathDto>($"/api/sessions/{restoreSession}/data-path", Ct))!;
            var written = Assert.Single(path.Edges, e => e.From == "server" && e.Kind == DataPathEdgeKinds.Data);
            Assert.Equal(("nbd", DataPathNodeKinds.Target), (written.Transport, path.Nodes.Single(n => n.Id == written.To).Kind));
            Assert.True(written.Bytes > 0, written.ToString());
            Assert.Equal(DataPathNodeKinds.Repository, path.Nodes.Single(n => n.Id == Assert.Single(path.Edges, e => e.To == "server").From).Kind);
            Assert.True(restored.Log.Any(l => l.Contains("Restoring the computer PC-07", StringComparison.Ordinal) && l.Contains("as the new VM 'pc-07-vm' (8 CPUs, 16.0 GB memory, EFI with Secure Boot, 1 disk(s), 1 NIC(s))", StringComparison.Ordinal)), restoredLog);
            Assert.Contains(restored.Log, l => l.Contains(@"Windows on C:\ on disk #0 is adapted to boot as a VM (storahci: start at boot; storahci: StartOverride removed; LSI_SAS: start at boot; " +
                "xenbus: off (Xen PV driver); xenfilt: off (Xen PV driver); class System: XENFILT removed from UpperFilters)", StringComparison.Ordinal));
            Assert.Contains(restored.Log, l => l.Contains("The NICs of pc-07-vm start disconnected: the computer PC-07 may still be on the network", StringComparison.Ordinal));
            Assert.Contains(restored.Log, l => l.Contains("The EFI system partition (SYSTEM, FAT32, disk #0) was backed up by an agent that stored part of FAT volumes as zeros", StringComparison.Ordinal));

            // The VM: one socket with the computer's CPUs, its memory, EFI with Secure Boot, LSI Logic SAS, E1000E without the computer's MAC.
            var vm = lab.FindVm("pc-07-vm")!.Value;
            Assert.Equal(("windows9_64Guest", "efi", "8", "16384"),
                (lab.Vcenter.Get(vm, "config.guestId")!.Value, lab.Vcenter.Get(vm, "config.firmware")!.Value, lab.Vcenter.Get(vm, "config.hardware.numCPU")!.Value, lab.Vcenter.Get(vm, "config.hardware.memoryMB")!.Value));
            var spec = lab.CreatedConfigs["pc-07-vm"];
            var devices = spec.Elements(FakeVcenterNs + "deviceChange").Select(c => c.Element(FakeVcenterNs + "device")!).ToList();
            Assert.Equal(["VirtualLsiLogicSASController", "VirtualDisk", "VirtualE1000e"], devices.Select(d => d.Attribute(XsiNs + "type")!.Value));
            Assert.Equal(("8", "true"), (spec.Element(FakeVcenterNs + "numCoresPerSocket")!.Value, spec.Element(FakeVcenterNs + "bootOptions")!.Element(FakeVcenterNs + "efiSecureBootEnabled")!.Value));
            var nic = Assert.Single(lab.VmNics(vm));
            Assert.Equal(("VirtualE1000e", lab.Network.Value, false), (nic.Type, nic.Network, nic.StartConnected));
            Assert.NotEqual("00:11:22:33:44:55", nic.Mac);

            // Its disk: the backup with the boot drivers started; nothing else differs, and the restore point is as it was.
            var restoredDisk = lab.Content(Assert.Single(lab.VmDisks(vm)).Uuid);
            Assert.Equal((0, 0), (Start(restoredDisk, offset, length, "storahci"), Start(restoredDisk, offset, length, "LSI_SAS")));
            var changed = Enumerable.Range(0, disk.Length).Count(i => disk[i] != restoredDisk[i]);
            Assert.InRange(changed, 1, 64 * 1024);
            var store = await _factory.Services.GetRequiredService<RepositoryManager>().GetAsync(repository.Id, Ct);
            await using (var reader = await store.OpenRestorePointAsync(point.Id, Ct))
            {
                Assert.Equal(3, Start(await ReadDiskAsync(reader, "disk0"), offset, length, "storahci"));
            }

            // Without the fixup the disk comes back exactly as backed up.
            var plain = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, TargetConnectionId = vcenter.Id, VmName = "pc-07-plain",
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
                DiskStorage = new() { ["disk0"] = lab.Datastore.Value }, NetworkMap = new() { ["0"] = lab.Network.Value },
                Machine = new MachineRestoreDto { Controller = "sata", Cpus = 2, MemoryBytes = 4L << 30, ApplyBootFixups = false },
            }, "Warning");
            Assert.DoesNotContain(plain.Log, l => l.Contains("adapted to boot", StringComparison.Ordinal));
            var plainVm = lab.FindVm("pc-07-plain")!.Value;
            Assert.Equal(("2", "4096"), (lab.Vcenter.Get(plainVm, "config.hardware.numCPU")!.Value, lab.Vcenter.Get(plainVm, "config.hardware.memoryMB")!.Value));
            Assert.Equal("VirtualAHCIController", lab.CreatedConfigs["pc-07-plain"].Elements(FakeVcenterNs + "deviceChange").First().Element(FakeVcenterNs + "device")!.Attribute(XsiNs + "type")!.Value);
            Assert.True(lab.Content(Assert.Single(lab.VmDisks(plainVm)).Uuid).AsSpan().SequenceEqual(disk), "the plain restore differs from the backup");

            // A network for every NIC of the computer.
            var noNetwork = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, TargetConnectionId = vcenter.Id, VmName = "pc-07-nonet",
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value, DiskStorage = new() { ["disk0"] = lab.Datastore.Value },
            }, "Failed");
            Assert.Contains(noNetwork.Log, l => l.Contains("Choose a network for the computer's NIC Ethernet (0).", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_computer_comes_back_as_a_hyperv_vm_of_generation_2_whose_windows_starts_the_synthetic_scsi_driver()
    {
        var client = await SignedInClientAsync();
        var host = new FakeHyperVHost("HV01", Path.Combine(_root, "hyperv", "hv01"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (hyperV, repository, running) = await StartHyperVAsync(client, [host], "hv01", stop.Token);
        try
        {
            // A UEFI PC with Secure Boot whose Windows starts Hyper-V's SCSI driver only on demand.
            var (disk, offset, length) = WindowsDisk(ahciStart: 3, hyperVDrivers: true);
            var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "p2v-hv-agent.log"));
            agent.Disks[WindowsDiskKey] = disk;
            agent.Partitions[WindowsDiskKey] =
            [
                new MachinePartition
                {
                    Number = 1, Offset = offset, Length = length, Type = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Volume = new MachineVolume { Path = @"\\?\Volume{00000000-0000-0000-0000-0000000000c1}\", MountPoints = [@"C:\"], FileSystem = "NTFS", IsSystem = true },
                },
                // An EFI system partition a newer agent read with the FAT bitmap from its data area.
                new MachinePartition
                {
                    Number = 2, Offset = 0, Length = 0, Type = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b",
                    Volume = new MachineVolume { Path = @"\\?\Volume{00000000-0000-0000-0000-0000000000e1}\", Label = "SYSTEM", FileSystem = "FAT32", DataAreaOffset = 4L << 20 },
                },
            ];
            await agent.StartAsync(Ct);
            var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
            var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "PC to Hyper-V", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

            var volume = Path.Combine(_root, "hyperv", "hv01");
            var restored = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, TargetConnectionId = hyperV.Id, VmName = "pc-07-vm",
                DiskStorage = new() { ["disk0"] = $"HV01|{volume}" }, NetworkMap = new() { ["0"] = "LAN" },
            });
            var log = string.Join("\n", restored.Log);
            Assert.Contains(@"Windows on C:\ on disk #0 is adapted to boot as a VM (storahci: start at boot; storahci: StartOverride removed; LSI_SAS: start at boot; storvsc: start at boot;", log, StringComparison.Ordinal);
            Assert.Contains("The NICs of pc-07-vm start without a switch: the computer PC-07 may still be on the network", log, StringComparison.Ordinal);
            Assert.Contains("on HV01 from the facts of the computer PC-07; its files are in", log, StringComparison.Ordinal);
            Assert.DoesNotContain("stored part of FAT volumes as zeros", log, StringComparison.Ordinal);

            // Generation 2 with the computer's CPUs and memory, Secure Boot with the Windows template, the disk on SCSI 0:0,
            // the synthetic NIC with a new MAC, not connected yet.
            var vm = host.Vm("pc-07-vm");
            var defined = vm.Defined!;
            Assert.Equal((2, 8, 16L << 30, false, true, Backdafuckup.HyperV.HyperVMachineConfig.MicrosoftWindowsTemplate),
                (defined.Generation, defined.ProcessorCount, defined.MemoryBytes, defined.DynamicMemory, defined.SecureBoot, defined.SecureBootTemplateId));
            Assert.Equal(("disk0", "SCSI", 0, 0), Assert.Single(defined.Disks) is var d ? (d.Key, d.ControllerType, d.Controller, d.Location) : default);
            Assert.Equal(("Ethernet", null, "LAN", false), Assert.Single(defined.Nics) is var n ? (n.Name, n.Mac, n.SwitchName, defined.ConnectNics) : default);
            Assert.Equal("Restored from the computer PC-07.", defined.Notes);

            // Its disk: the backup with the boot drivers of the synthetic controller and the VMBus started.
            var restoredDisk = vm.Disk("disk0").Read(0, (int)vm.Disk("disk0").Size);
            Assert.Equal((0, 0, 0), (Start(restoredDisk, offset, length, "storvsc"), Start(restoredDisk, offset, length, "vmbus"), Start(restoredDisk, offset, length, "storahci")));
            Assert.InRange(Enumerable.Range(0, disk.Length).Count(i => disk[i] != restoredDisk[i]), 1, 64 * 1024);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_computer_comes_back_as_an_xcpng_vm_from_the_template_of_its_windows()
    {
        var client = await SignedInClientAsync();
        _pool.AddTemplate("Windows 10 (64-bit)");
        _pool.AddTemplate("Windows 11", vcpus: 2, memory: 4L << 30);
        _pool.AddTemplate("Other install media");
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "P2V", Path = Path.Combine(_root, "p2v-xen") }, Ct));

        var (disk, offset, length) = WindowsDisk(ahciStart: 0);
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "p2v-xen-agent.log"));
        agent.Disks[WindowsDiskKey] = disk;
        agent.Partitions[WindowsDiskKey] =
        [
            new MachinePartition
            {
                Number = 1, Offset = offset, Length = length, Type = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                Volume = new MachineVolume { Path = @"\\?\Volume{00000000-0000-0000-0000-0000000000c2}\", MountPoints = [@"C:\"], FileSystem = "NTFS", IsSystem = true },
            },
        ];
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var computers = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "PC to XCP-ng", ConnectionId = computers.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
        }, Ct));
        var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct))).SessionId);
        Assert.Equal("Succeeded", run.Session.State);
        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

        var sr = XapiRecord.Str(_pool.Records("SR").First(), "uuid");
        var network = XapiRecord.Str(_pool.Records("network").First(), "uuid");
        var restored = await RestoreVsphereAsync(client, new RestoreRequestDto
        {
            RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, TargetConnectionId = connection.Id, VmName = "pc-07-xen",
            DiskStorage = new() { ["disk0"] = sr }, NetworkMap = new() { ["0"] = network }, PowerOn = true,
            Machine = new MachineRestoreDto { Cpus = 4, MemoryBytes = 8L << 30 },
        }, "Warning");
        var log = string.Join("\n", restored.Log);
        Assert.Contains("from the template 'Windows 11' with the facts of the computer PC-07: 4 CPUs, 8192 MiB memory, UEFI, 1 disk(s), an empty CD drive for the guest tools.", log, StringComparison.Ordinal);
        Assert.Contains("The computer booted with Secure Boot, but the pool has no UEFI certificates", log, StringComparison.Ordinal);
        Assert.Contains("The NICs of pc-07-xen pass no traffic (locking mode 'disabled')", log, StringComparison.Ordinal);
        Assert.Contains("is adapted to boot as a VM (storahci: StartOverride removed; LSI_SAS: start at boot)", log, StringComparison.Ordinal);

        var (vm, vbds, vifs) = _pool.VmByName("pc-07-xen");
        Assert.False(XapiRecord.Bool(vm, "is_a_template"));
        Assert.Equal("Running", XapiRecord.Str(vm, "power_state"));
        Assert.Equal((4L, 4L, 8L << 30, 8L << 30), (XapiRecord.Long(vm, "VCPUs_max"), XapiRecord.Long(vm, "VCPUs_at_startup"), XapiRecord.Long(vm, "memory_static_max"), XapiRecord.Long(vm, "memory_dynamic_min")));
        Assert.Equal(("uefi", "cd"), (XapiRecord.Map(vm, "HVM_boot_params")["firmware"], XapiRecord.Map(vm, "HVM_boot_params")["order"]));
        Assert.Equal(("4", "false", "true"), (XapiRecord.Map(vm, "platform")["cores-per-socket"], XapiRecord.Map(vm, "platform")["secureboot"], XapiRecord.Map(vm, "platform")["viridian"]));
        Assert.False(XapiRecord.Map(vm, "other_config").ContainsKey("disks"));
        Assert.Equal([("0", "Disk", true), ("3", "CD", false)], vbds.Select(v => (XapiRecord.Str(v, "userdevice"), XapiRecord.Str(v, "type"), XapiRecord.Bool(v, "bootable"))).Order());
        var vif = Assert.Single(vifs);
        Assert.Equal(("0", "disabled"), (XapiRecord.Str(vif, "device"), XapiRecord.Str(vif, "locking_mode")));
        var restoredDisk = _pool.VdiContentByRef(XapiRecord.Str(vbds.Single(v => XapiRecord.Str(v, "type") == "Disk"), "VDI"));
        Assert.Equal((0, 0), (Start(restoredDisk, offset, length, "storahci"), Start(restoredDisk, offset, length, "LSI_SAS")));
    }

    [Fact]
    public async Task A_computer_runs_as_an_instant_recovery_vm_on_vsphere_with_the_boot_fixup_in_its_overlay()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            var (disk, offset, length) = WindowsDisk(ahciStart: 3);
            var agentHttp = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            // 2 GiB: its swap file goes into the instant recovery's datastore, whatever this machine's disk has free.
            await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "ir-agent.log")) { MemoryBytes = 2L << 30 };
            agent.Disks[WindowsDiskKey] = disk;
            agent.Partitions[WindowsDiskKey] =
            [
                new MachinePartition
                {
                    Number = 1, Offset = offset, Length = length, Type = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Volume = new MachineVolume { Path = @"\\?\Volume{00000000-0000-0000-0000-0000000000c3}\", MountPoints = [@"C:\"], FileSystem = "NTFS", IsSystem = true },
                },
            ];
            await agent.StartAsync(Ct);
            var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
            var computers = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "PC instant", ConnectionId = computers.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

            // A computer's NIC has no network of its own: without one the start fails before anything is made.
            var failed = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = vcenter.Id, HostId = lab.Host.Value, Vms = [new InstantRecoveryVmRequestDto(point.Id)], FolderId = lab.TestFolder.Value,
            }, Ct))).SessionId;
            Assert.Equal("Failed", (await WaitForSessionAsync(client, failed)).Session.State);
            Assert.Contains(await SessionLogAsync(client, failed), l => l.Contains("PC-07 (instant): choose a network for the computer's NIC Ethernet (0).", StringComparison.Ordinal));
            Assert.Null(lab.FindVm("PC-07 (instant)"));

            var sessionId = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = vcenter.Id, HostId = lab.Host.Value, FolderId = lab.TestFolder.Value,
                Vms = [new InstantRecoveryVmRequestDto(point.Id, NetworkMap: new Dictionary<string, string> { ["0"] = lab.Network.Value })],
            }, Ct))).SessionId;
            var recovery = await WaitForRecoveryAsync(sessionId, InstantRecoveryState.Running);
            // The VM: built from the computer's facts, powered on, its NIC on the chosen network (disconnected), its disk the flat file.
            var vm = lab.FindVm("PC-07 (instant)")!.Value;
            Assert.Equal(("poweredOn", "efi", "8"), (lab.Vcenter.Get(vm, "runtime.powerState")!.Value, lab.Vcenter.Get(vm, "config.firmware")!.Value, lab.Vcenter.Get(vm, "config.hardware.numCPU")!.Value));
            Assert.Equal(["VirtualLsiLogicSASController", "VirtualDisk", "VirtualE1000e"],
                lab.CreatedConfigs["PC-07 (instant)"].Elements(FakeVcenterNs + "deviceChange").Select(c => c.Element(FakeVcenterNs + "device")!.Attribute(XsiNs + "type")!.Value));
            var nic = Assert.Single(lab.VmNics(vm));
            Assert.Equal(("VirtualE1000e", lab.Network.Value, false), (nic.Type, nic.Network, nic.StartConnected));
            Assert.Equal([$"[{recovery.DatastoreName}] PC-07 (instant)/disk0.vmdk"], lab.VmDisks(vm).Select(d => d.FileName));

            // Over NFS the disk reads with the fixup (in the overlay); the restore point is as it was.
            var export = _factory.Services.GetRequiredService<NfsServerHost>().Exports.FindByPath(recovery.ExportPath)!;
            var flat = await ReadFileAsync(export, "PC-07 (instant)", "disk0-flat.vmdk");
            Assert.Equal((0, 0, 4), (Start(flat, offset, length, "storahci"), Start(flat, offset, length, "LSI_SAS"), Start(flat, offset, length, "xenfilt")));
            Assert.InRange(Enumerable.Range(0, disk.Length).Count(i => disk[i] != flat[i]), 1, 64 * 1024);
            var store = await _factory.Services.GetRequiredService<RepositoryManager>().GetAsync(repository.Id, Ct);
            await using (var reader = await store.OpenRestorePointAsync(point.Id, Ct))
            {
                Assert.Equal(3, Start(await ReadDiskAsync(reader, "disk0"), offset, length, "storahci"));
            }

            Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync($"/api/instant-recoveries/{sessionId}/stop", null, Ct)).StatusCode);
            Assert.Equal("Succeeded", (await WaitForSessionAsync(client, sessionId)).Session.State);
            Assert.Null(lab.FindVm("PC-07 (instant)"));
            var log = await SessionLogAsync(client, sessionId);
            Assert.Contains(log, l => l.Contains("PC-07 (instant): the computer PC-07 runs as a VM with 8 CPUs, 2048 MiB memory, EFI, LSI Logic SAS and E1000E", StringComparison.Ordinal));
            Assert.Contains(log, l => l.Contains(@"Windows on C:\ on disk #0 is adapted to boot as a VM (", StringComparison.Ordinal) && l.Contains("xenfilt: off (Xen PV driver)", StringComparison.Ordinal));
            Assert.True(log.Any(l => l.Contains("from the facts of the computer PC-07", StringComparison.Ordinal)), string.Join("\n", log));

        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    private static readonly System.Xml.Linq.XNamespace FakeVcenterNs = "urn:vim25";
    private static readonly System.Xml.Linq.XNamespace XsiNs = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>A GPT disk with C: holding a SYSTEM hive (storahci with a StartOverride, LSI_SAS off), and C:'s place on it.</summary>
    /// <param name="hyperVDrivers">Also Hyper-V's synthetic SCSI driver (on demand) and VMBus (at boot), as a physical Windows has them.</param>
    private static (byte[] Disk, long Offset, long Length) WindowsDisk(int ahciStart, bool hyperVDrivers = false)
    {
        var disk = WindowsTestDisk.Create([new WindowsTestDisk.Volume('C', 40, new Dictionary<string, byte[]> { ["Users/Public/hello.txt"] = "hello"u8.ToArray() })], system: root =>
        {
            var services = root.CreateSubKey(@"ControlSet001\Services");
            var ahci = services.CreateSubKey("storahci");
            ahci.SetValue("Start", ahciStart, RegistryValueType.Dword);
            ahci.CreateSubKey("StartOverride").SetValue("0", 3, RegistryValueType.Dword);
            services.CreateSubKey("LSI_SAS").SetValue("Start", 3, RegistryValueType.Dword);
            services.CreateSubKey("stornvme").SetValue("Start", 0, RegistryValueType.Dword);
            if (hyperVDrivers)
            {
                services.CreateSubKey("storvsc").SetValue("Start", 3, RegistryValueType.Dword);
                services.CreateSubKey("vmbus").SetValue("Start", 0, RegistryValueType.Dword);
            }

            // A VM of XCP-ng with its PV drivers, backed up as a computer.
            services.CreateSubKey("xenbus").SetValue("Start", 0, RegistryValueType.Dword);
            services.CreateSubKey("xenfilt").SetValue("Start", 0, RegistryValueType.Dword);
            var system = root.CreateSubKey(@"ControlSet001\Control\Class\{4d36e97d-e325-11ce-bfc1-08002be10318}");
            system.SetValue("Class", "System", RegistryValueType.String);
            system.SetValue("UpperFilters", new[] { "XENFILT" }, RegistryValueType.MultiString);
        });
        using var raw = new DiscUtils.Raw.Disk(new MemoryStream(disk, writable: false), Ownership.Dispose);
        var partition = raw.Partitions!.Partitions[0];
        return (disk, partition.FirstSector * 512, partition.SectorCount * 512);
    }

    /// <summary>The Start value of a service in the SYSTEM hive of the NTFS volume at <paramref name="offset"/>.</summary>
    private static int? Start(byte[] disk, long offset, long length, string service)
    {
        using var volume = new SubStream(new MemoryStream(disk, writable: false), offset, length);
        using var ntfs = new NtfsFileSystem(volume);
        using var file = ntfs.OpenFile(@"Windows\System32\config\SYSTEM", FileMode.Open, FileAccess.Read);
        using var hive = new RegistryHive(file, Ownership.None);
        return hive.Root.OpenSubKey($@"ControlSet001\Services\{service}")?.GetValue("Start") as int?;
    }
}
