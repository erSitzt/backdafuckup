using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Backdafuckup.Contracts;
using Backdafuckup.Nfs;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.InstantRecovery;
using Backdafuckup.Xen.Xapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Instant recovery on XCP-ng (computer backup spec, phase 2b) against the fake pool: the export as an NFS SR of fixed
/// VHDs, the VM around the scanned VDIs, live storage migration disk by disk, a stop, and a start whose SR cannot attach.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    private static readonly NfsCaller XenHostCaller = new(new AuthSys(0, "xcp-host-1", 0, 0, []), new IPEndPoint(IPAddress.Loopback, 900));

    [Fact]
    public async Task An_xcpng_vm_runs_from_its_restore_point_as_an_nfs_sr_of_fixed_vhds_and_is_migrated_disk_by_disk()
    {
        var client = await SignedInClientAsync();
        var image = RandomNumberGenerator.GetBytes(6 << 20);
        image.AsSpan(2 << 20, 1 << 20).Clear();
        var point = await BackUpImageAsync(client, "app07", image);
        var pool = (await client.GetFromJsonAsync<List<ConnectionDto>>("/api/connections", Ct))!.Single(c => c.Kind == "XenServer");
        var hostUuid = XapiRecord.Str(_pool.Records("host").Single(), "uuid");
        var nfs = _factory!.Services.GetRequiredService<NfsServerHost>();
        _pool.ScanNfsSr = (srUuid, config) => ScanExport(nfs, config["serverpath"], srUuid);

        var check = (await client.GetFromJsonAsync<InstantRecoveryHostDto>($"/api/instant-recoveries/host?connectionId={pool.Id}&hostId={hostUuid}", Ct))!;
        Assert.Equal(("xcp-host-1", "127.0.0.1", 1), (check.Name, check.MountFrom, check.NfsMounts)); // the pool's shared NFS SR
        Assert.Equal(["127.0.0.1"], check.Addresses);
        Assert.Empty(check.Problems);

        // The host cannot mount the export: the start fails, and its SR is forgotten again.
        _pool.NfsAttachFails = "mount failed on server `127.0.0.1` with return code 32";
        var failedId = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
        {
            ConnectionId = pool.Id, HostId = hostUuid, Vms = [new InstantRecoveryVmRequestDto(point.Id)],
        }, Ct))).SessionId;
        var failed = await WaitForRecoveryAsync(failedId, InstantRecoveryState.Failed);
        Assert.Contains("XCP-ng host xcp-host-1 could not attach 127.0.0.1:/bdfu/", failed.Message, StringComparison.Ordinal);
        Assert.Contains("NFS mount error [opterr=mount failed on server `127.0.0.1` with return code 32]", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_pool.Records("SR"), s => XapiRecord.Str(s, "name_label") == failed.DatastoreName);
        Assert.Contains($"forget {failed.DatastoreName}", _pool.StorageEvents);
        _pool.NfsAttachFails = null;

        // The start: an NFS SR of our own on the export, the disk a fixed VHD in its directory, the VM around the scanned VDI.
        var sessionId = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
        {
            ConnectionId = pool.Id, HostId = hostUuid, Vms = [new InstantRecoveryVmRequestDto(point.Id)],
        }, Ct))).SessionId;
        var recovery = await WaitForRecoveryAsync(sessionId, InstantRecoveryState.Running);
        var sr = _pool.Records("SR").Single(s => XapiRecord.Str(s, "name_label") == recovery.DatastoreName);
        var srUuid = XapiRecord.Str(sr, "uuid");
        Assert.Equal(srUuid, recovery.DatastoreId);
        Assert.Equal(("nfs", false), (XapiRecord.Str(sr, "type"), XapiRecord.Bool(sr, "shared")));
        Assert.Equal(recovery.DatastoreName, XapiRecord.Map(sr, "other_config")["backdafuckup.instant-recovery"]);
        Assert.Equal([$"introduce {recovery.DatastoreName} ({srUuid})", $"plug 127.0.0.1:{recovery.ExportPath}", $"scan {recovery.DatastoreName}: 1 disk(s)"],
            _pool.StorageEvents.SkipWhile(e => !e.Contains(srUuid, StringComparison.Ordinal)).ToList());
        Assert.Equal(["127.0.0.1"], recovery.AllowedClients);

        var vm = _pool.Records("VM").Single(v => XapiRecord.Str(v, "name_label") == "app07 (instant)");
        Assert.Equal(("Running", recovery.DatastoreName), (XapiRecord.Str(vm, "power_state"), XapiRecord.Map(vm, "other_config")["backdafuckup.instant-recovery"]));
        var vdi = DiskOf(vm);
        Assert.Equal((srUuid, "app07 disk 0 (instant recovery)", image.LongLength), (SrUuidOf(vdi), XapiRecord.Str(vdi, "name_label"), XapiRecord.Long(vdi, "virtual_size")));
        Assert.All(_pool.Records("VIF").Where(v => XapiRecord.Str(v, "VM") == RefOf("VM", XapiRecord.Str(vm, "uuid"))),
            vif => Assert.Equal("disabled", XapiRecord.Str(vif, "locking_mode")));

        // The export: the SR's directory holds the restore point's disk as a dynamic VHD (footer copy first, as the storage
        // manager's fast scan reads it), and no hard links for the storage manager.
        var export = nfs.Exports.All.Single(e => e.Path == recovery.ExportPath);
        var file = await ReadFileAsync(export, srUuid, $"{XapiRecord.Str(vdi, "uuid")}.vhd");
        Assert.Equal(file[..512], file[^512..]);
        Assert.Equal("conectix", Encoding.ASCII.GetString(file, 0, 8));
        var vhd = await Backdafuckup.Lvhd.VhdChainReader.OpenAsync([new FileBytes(file)], Ct);
        var info = Assert.Single(vhd.Members);
        Assert.Equal((3, Guid.Parse(XapiRecord.Str(vdi, "uuid")), image.LongLength), (info.DiskType, info.UniqueId, info.CurrentSize));
        var content = new byte[image.Length];
        await vhd.ReadAsync(0, content, Ct);
        Assert.Equal(image, content);
        Assert.Equal("0"u8.ToArray(), await ReadFileAsync(export, srUuid, "sm-hardlink.conf"));

        // Migrated to the pool's shared SR, live, one disk per task; then the SR is detached and forgotten.
        var target = XapiRecord.Str(_pool.Records("SR").Single(s => XapiRecord.Str(s, "name_label") == "NFS storage"), "uuid");
        using (var own = await client.PostAsJsonAsync($"/api/instant-recoveries/{sessionId}/migrate", new MigrateInstantRecoveryDto(srUuid), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, own.StatusCode);
        }

        (await client.PostAsJsonAsync($"/api/instant-recoveries/{sessionId}/migrate", new MigrateInstantRecoveryDto(target), Ct)).EnsureSuccessStatusCode();
        await WaitForRecoveryAsync(sessionId, InstantRecoveryState.Migrated);
        vm = _pool.Records("VM").Single(v => XapiRecord.Str(v, "name_label") == "app07 (instant)");
        Assert.Equal(target, SrUuidOf(DiskOf(vm)));
        Assert.DoesNotContain(_pool.Records("SR"), s => XapiRecord.Str(s, "uuid") == srUuid);
        Assert.Equal([$"pool_migrate {XapiRecord.Str(vdi, "uuid")} to NFS storage", $"unplug {recovery.DatastoreName}", $"forget {recovery.DatastoreName}"],
            _pool.StorageEvents.SkipWhile(e => !e.StartsWith("pool_migrate", StringComparison.Ordinal)).ToList());
        Assert.DoesNotContain(nfs.Exports.All, e => e.Path == recovery.ExportPath);
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, sessionId)).Session.State);
        var log = await SessionLogAsync(client, sessionId);
        Assert.Contains(log, l => l.Contains("Moving disk app07 disk 0 (instant recovery) (6.0 MiB) of VM app07 (instant) to SR NFS storage by live storage migration", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("VM app07 (instant) now runs from datastore NFS storage.", StringComparison.Ordinal));

        // A second one, stopped: the VM goes, its disks only on the SR, which goes too; the migrated VM is not touched.
        var secondId = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
        {
            ConnectionId = pool.Id, HostId = hostUuid, Vms = [new InstantRecoveryVmRequestDto(point.Id, "app07 (test)")], ConnectNics = true,
        }, Ct))).SessionId;
        var second = await WaitForRecoveryAsync(secondId, InstantRecoveryState.Running);
        var testVm = _pool.Records("VM").Single(v => XapiRecord.Str(v, "name_label") == "app07 (test)");
        Assert.All(_pool.Records("VIF").Where(v => XapiRecord.Str(v, "VM") == RefOf("VM", XapiRecord.Str(testVm, "uuid"))),
            vif => Assert.Equal("network_default", XapiRecord.Str(vif, "locking_mode")));
        (await client.PostAsync($"/api/instant-recoveries/{secondId}/stop", null, Ct)).EnsureSuccessStatusCode();
        await WaitForRecoveryAsync(secondId, InstantRecoveryState.Stopped);
        Assert.DoesNotContain(_pool.Records("VM"), v => XapiRecord.Str(v, "name_label") == "app07 (test)");
        Assert.DoesNotContain(_pool.Records("SR"), s => XapiRecord.Str(s, "name_label") == second.DatastoreName);
        Assert.Contains(_pool.Records("VM"), v => XapiRecord.Str(v, "name_label") == "app07 (instant)");
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, secondId)).Session.State);
        var stopLog = await SessionLogAsync(client, secondId);
        Assert.Contains(stopLog, l => l.Contains("powered off and removed from the XCP-ng pool", StringComparison.Ordinal));
        Assert.Contains(stopLog, l => l.Contains($"SR {second.DatastoreName} ({second.DatastoreId}) detached from the pool lab-pool and forgotten", StringComparison.Ordinal));

        JsonObject DiskOf(JsonObject record) =>
            _pool.Records("VDI").Single(d => _pool.Records("VBD").Any(b => XapiRecord.Str(b, "VM") == RefOf("VM", XapiRecord.Str(record, "uuid"))
                && XapiRecord.Str(b, "type") == "Disk" && XapiRecord.Str(b, "VDI") == RefOf("VDI", XapiRecord.Str(d, "uuid"))));

        string SrUuidOf(JsonObject disk) => XapiRecord.Str(_pool.Records("SR").Single(s => RefOf("SR", XapiRecord.Str(s, "uuid")) == XapiRecord.Str(disk, "SR")), "uuid");

        string RefOf(string table, string uuid) => _pool.RefOf(table, uuid);
    }

    [Fact]
    public async Task An_instant_recovery_on_xcpng_can_leave_out_a_disk_the_restore_point_does_not_contain()
    {
        var client = await SignedInClientAsync();
        var (vmUuid, disks) = _pool.AddVm("app08", 4L << 20, 2L << 20);
        _pool.RenameDisk(disks[1], "app08 scratch [NOBAK]");
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Lean", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 3, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(vmUuid, "app08")], RetryCount = 0,
        }, Ct));
        var backup = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct));
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, backup.SessionId)).Session.State);
        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
        var hostUuid = XapiRecord.Str(_pool.Records("host").Single(), "uuid");
        var nfs = _factory!.Services.GetRequiredService<NfsServerHost>();
        _pool.ScanNfsSr = (srUuid, config) => ScanExport(nfs, config["serverpath"], srUuid);

        var sessionId = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
        {
            ConnectionId = connection.Id, HostId = hostUuid, Vms = [new InstantRecoveryVmRequestDto(point.Id)], LeaveOutDisksNotBackedUp = true,
        }, Ct))).SessionId;
        await WaitForRecoveryAsync(sessionId, InstantRecoveryState.Running);

        // The import needed the empty disk; the VM runs without it.
        var vm = _pool.Records("VM").Single(v => XapiRecord.Str(v, "name_label") == "app08 (instant)");
        var vbds = _pool.Records("VBD").Where(b => XapiRecord.Str(b, "VM") == _pool.RefOf("VM", XapiRecord.Str(vm, "uuid")) && XapiRecord.Str(b, "type") == "Disk").ToList();
        Assert.Equal("0", XapiRecord.Str(Assert.Single(vbds), "userdevice"));
        // The session runs on: its log may come a moment later.
        var log = await SessionLogAsync(client, sessionId);
        for (var wait = 0; wait < 100 && !log.Any(l => l.Contains("is left out of the VM", StringComparison.Ordinal)); wait++)
        {
            await Task.Delay(100, Ct);
            log = await SessionLogAsync(client, sessionId);
        }

        Assert.Contains(log, l => l.Contains("app08 (instant): disk app08 scratch [NOBAK] is not in the restore point and is left out of the VM.", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains("in the instant recovery it starts empty", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_computer_runs_as_an_instant_recovery_vm_on_xcpng_from_the_template_of_its_windows_keeping_its_xen_drivers()
    {
        var client = await SignedInClientAsync();
        _pool.AddTemplate("Windows 11", vcpus: 2, memory: 4L << 30);
        _pool.AddTemplate("Other install media");
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "IR", Path = Path.Combine(_root, "ir-xen") }, Ct));
        var (disk, offset, length) = WindowsDisk(ahciStart: 3);
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "ir-xen-agent.log")) { MemoryBytes = 4L << 30 };
        agent.Disks[WindowsDiskKey] = disk;
        agent.Partitions[WindowsDiskKey] =
        [
            new Backdafuckup.Agent.Protocol.MachinePartition
            {
                Number = 1, Offset = offset, Length = length, Type = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                Volume = new Backdafuckup.Agent.Protocol.MachineVolume { Path = @"\\?\Volume{00000000-0000-0000-0000-0000000000c4}\", MountPoints = [@"C:\"], FileSystem = "NTFS", IsSystem = true },
            },
        ];
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var computers = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "PC instant on XCP-ng", ConnectionId = computers.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
        }, Ct));
        var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct))).SessionId);
        Assert.Equal("Succeeded", run.Session.State);
        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

        var hostUuid = XapiRecord.Str(_pool.Records("host").Single(), "uuid");
        var network = XapiRecord.Str(_pool.Records("network").First(), "uuid");
        var nfs = _factory.Services.GetRequiredService<NfsServerHost>();
        _pool.ScanNfsSr = (srUuid, config) => ScanExport(nfs, config["serverpath"], srUuid);
        var sessionId = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
        {
            ConnectionId = connection.Id, HostId = hostUuid,
            Vms = [new InstantRecoveryVmRequestDto(point.Id, NetworkMap: new Dictionary<string, string> { ["0"] = network })],
        }, Ct))).SessionId;
        var recovery = await WaitForRecoveryAsync(sessionId, InstantRecoveryState.Running);

        // The VM: the Windows 11 template with the computer's facts, its disk the scanned VDI on our SR, its NIC without traffic.
        var (vm, vbds, vifs) = _pool.VmByName("PC-07 (instant)");
        Assert.Equal(("Running", "uefi", 8L), (XapiRecord.Str(vm, "power_state"), XapiRecord.Map(vm, "HVM_boot_params")["firmware"], XapiRecord.Long(vm, "VCPUs_max")));
        Assert.Equal(recovery.DatastoreName, XapiRecord.Map(vm, "other_config")["backdafuckup.instant-recovery"]);
        var vdiRef = XapiRecord.Str(vbds.Single(v => XapiRecord.Str(v, "type") == "Disk"), "VDI");
        var vdi = _pool.Records("VDI").Single(d => _pool.RefOf("VDI", XapiRecord.Str(d, "uuid")) == vdiRef);
        Assert.Equal(recovery.DatastoreId, XapiRecord.Str(_pool.Records("SR").Single(s => _pool.RefOf("SR", XapiRecord.Str(s, "uuid")) == XapiRecord.Str(vdi, "SR")), "uuid"));
        Assert.Equal("disabled", XapiRecord.Str(Assert.Single(vifs), "locking_mode"));

        // Over NFS the disk reads with the fixup for Xen: the storage drivers start at boot, the Xen drivers stay as they were.
        var export = nfs.Exports.All.Single(e => e.Path == recovery.ExportPath);
        var vhd = await Backdafuckup.Lvhd.VhdChainReader.OpenAsync([new FileBytes(await ReadFileAsync(export, recovery.DatastoreId!, $"{XapiRecord.Str(vdi, "uuid")}.vhd"))], Ct);
        var file = new byte[vhd.Capacity];
        await vhd.ReadAsync(0, file, Ct);
        Assert.Equal((0, 0, 0), (Start(file, offset, length, "storahci"), Start(file, offset, length, "LSI_SAS"), Start(file, offset, length, "xenfilt")));

        (await client.PostAsync($"/api/instant-recoveries/{sessionId}/stop", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, sessionId)).Session.State);
        Assert.DoesNotContain(_pool.Records("VM"), v => XapiRecord.Str(v, "name_label") == "PC-07 (instant)");
        Assert.DoesNotContain(_pool.Records("SR"), s => XapiRecord.Str(s, "name_label") == recovery.DatastoreName);
        var log = await SessionLogAsync(client, sessionId);
        Assert.Contains(log, l => l.Contains("the computer PC-07 runs as a VM with 8 CPUs, 4096 MiB memory, EFI, built from the pool's template for its Windows", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("from the template 'Windows 11' with the facts of the computer PC-07", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains("xenfilt: off", StringComparison.Ordinal));
    }

    private sealed class FileBytes(byte[] data) : Backdafuckup.Lvhd.IBlockSource
    {
        public long Size => data.LongLength;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            data.AsMemory((int)offset, destination.Length).CopyTo(destination);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>What the storage manager's scan sees in the SR's directory of the export: each VHD's UUID and virtual size (from its footer).</summary>
    private static List<(string Uuid, long VirtualSize)> ScanExport(NfsServerHost nfs, string serverPath, string srUuid)
    {
        var export = nfs.Exports.All.Single(e => e.Path == serverPath);
        var fs = export.FileSystem;
        var directory = fs.LookupAsync(XenHostCaller, fs.RootHandle, srUuid, Ct).AsTask().GetAwaiter().GetResult().Handle;
        var listing = fs.ReadDirectoryAsync(XenHostCaller, directory, 0, 0, plus: true, Ct).AsTask().GetAwaiter().GetResult();
        var found = new List<(string, long)>();
        foreach (var entry in listing.Entries.Where(e => e.Name.EndsWith(".vhd", StringComparison.Ordinal)))
        {
            var handle = fs.LookupAsync(XenHostCaller, directory, entry.Name, Ct).AsTask().GetAwaiter().GetResult().Handle;
            var size = (long)fs.GetAttributesAsync(XenHostCaller, handle, Ct).AsTask().GetAwaiter().GetResult().Size;
            var footer = fs.ReadAsync(XenHostCaller, handle, size - 512, 512, Ct).AsTask().GetAwaiter().GetResult().Data.ToArray();
            Assert.Equal("conectix", Encoding.ASCII.GetString(footer, 0, 8));
            found.Add((entry.Name[..^4], (long)BinaryPrimitives.ReadUInt64BigEndian(footer.AsSpan(48))));
        }

        return found;
    }
}
