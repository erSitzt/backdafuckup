using System.ComponentModel;
using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Proxy.HyperV;
using Backdafuckup.Proxy.Windows;

namespace Backdafuckup.Proxy.Tests;

/// <summary>
/// The Hyper-V module of the Windows host agent on Linux (spec 2026-12-13-2014, Task 4): the scripts it sends to Windows
/// PowerShell, how it reads their answers, change tracking through virtdisk, and the module's commands. Windows sits
/// behind fakes.
/// </summary>
public sealed class HyperVHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakePowerShell
    {
        public List<string> Scripts { get; } = [];

        public List<(string Contains, int Code, string Output)> Rules { get; } = [];

        public PowerShellRunner Runner => (script, _) =>
        {
            Scripts.Add(script);
            var rule = Rules.FirstOrDefault(r => script.Contains(r.Contains, StringComparison.Ordinal));
            return Task.FromResult(rule.Contains is null ? (0, string.Empty) : (rule.Code, rule.Output));
        };

        public FakePowerShell On(string contains, string output, int code = 0)
        {
            Rules.Add((contains, code, output));
            return this;
        }
    }

    private sealed class FakeVirtualDisks : IVirtualDiskApi
    {
        public Dictionary<string, (bool, string?)> States { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Queries { get; } = [];

        public (bool Enabled, string? MostRecentId) TrackingState(string path) =>
            States.TryGetValue(path, out var state) ? state : throw new Win32Exception(5, $"OpenVirtualDisk({path}) for information failed: 5");

        public HyperVChanges QueryChanges(string path, string rctId, long length)
        {
            Queries.Add($"{path} {rctId} {length}");
            return new HyperVChanges([new HyperVRange(0, 4096)], NoData: false);
        }

        public List<string> Resets { get; } = [];

        public string ResetTracking(string path)
        {
            Resets.Add(path);
            return "rctX:9f2c:00000001";
        }
    }

    [Fact]
    public async Task The_host_and_its_cluster_are_read_and_missing_modules_installed_once()
    {
        var shell = new FakePowerShell()
            .On("Install-WindowsFeature Hyper-V-PowerShell", "Hyper-V-PowerShell")
            .On("IPGlobalProperties", """{"ComputerName":"HV01","Fqdn":"hv01.lab.example","OsVersion":"10.0.26100","Cluster":{"Name":"hvc","Fqdn":"hvc.lab.example","Nodes":["HV01","HV02"],"SharedVolumes":[{"Name":"Volume1","Path":"C:\\ClusterStorage\\Volume1","SizeBytes":64424509440,"FreeBytes":32212254720}]}}""");
        var log = new List<string>();
        var host = new WindowsHyperVHost(shell.Runner, new FakeVirtualDisks(), log.Add);

        var facts = await host.FactsAsync(Ct);
        await host.FactsAsync(Ct);

        Assert.Equal("HV01", facts.ComputerName);
        Assert.Equal(["HV01", "HV02"], facts.Cluster!.Nodes);
        Assert.Equal(@"C:\ClusterStorage\Volume1", Assert.Single(facts.Cluster.SharedVolumes).Path);
        Assert.True(facts.Answers("HVC.lab.example."));
        Assert.Single(shell.Scripts, s => s.Contains("Install-WindowsFeature", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("installed Hyper-V-PowerShell", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Vms_are_read_as_Windows_PowerShell_writes_them()
    {
        var shell = new FakePowerShell().On("Msvm_VssComponent", """
            WARNING: something unrelated
            [{"Id":"c75dbab2-06ed-4dd2-a42e-92b6020a75e6","Name":"app01","State":"Running","Generation":2,"ConfigurationVersion":"12.0","ProcessorCount":2,"MemoryBytes":4294967296,"DynamicMemory":true,"MemoryMinimumBytes":1073741824,"MemoryMaximumBytes":17179869184,"SecureBoot":true,"SecureBootTemplateId":"1734c6e8-3154-4dda-ba5f-a874cc483422","BiosGuid":"0E4F3F0A-1111-2222-3333-444455556666","ConfigurationPath":"C:\\ClusterStorage\\Volume1\\app01","Clustered":true,"OwnerNode":"HV02","VssIntegration":true,"Disks":[{"Key":"scsi0:0","ControllerType":"SCSI","Controller":0,"Location":0,"Kind":"vhdx","Path":"C:\\ClusterStorage\\Volume1\\app01\\app01.vhdx","VirtualSize":42949672960,"DiskId":"AB0FB3C1-F35B-4D18-9C0F-7A4C2F7E1F55"}],"Nics":[{"Name":"Network Adapter","Mac":"00155D0A0B0C","SwitchName":"LAN","VlanId":15,"DeviceId":"55b20c5e-7f8b-49b2-9c70-617eb1545b52"}],"Notes":""},
             {"Id":"D2A1B0F3-0000-4000-8000-000000000001","Name":"old","State":"OffCritical","Generation":1,"ConfigurationVersion":"9.0","ProcessorCount":1,"MemoryBytes":1073741824,"DynamicMemory":false,"SecureBoot":false,"SecureBootTemplateId":null,"BiosGuid":null,"ConfigurationPath":"D:\\VMs\\old","Clustered":false,"OwnerNode":null,"VssIntegration":false,"Disks":[{"Key":"ide0:0","ControllerType":"IDE","Controller":0,"Location":0,"Kind":"passthrough","Path":null,"VirtualSize":0,"DiskId":null}],"Nics":[],"Notes":null}]
            """.Replace("\n {", " {", StringComparison.Ordinal));
        var host = new WindowsHyperVHost(shell.Runner, new FakeVirtualDisks(), _ => { });

        var vms = await host.VmsAsync(null, Ct);
        var one = await host.VmsAsync("C75DBAB2-06ED-4DD2-A42E-92B6020A75E6", Ct);

        Assert.Equal(2, vms.Count);
        Assert.Equal("C75DBAB2-06ED-4DD2-A42E-92B6020A75E6", vms[0].Id);
        Assert.Equal("running", vms[0].State);
        Assert.Equal("other", vms[1].State);
        Assert.Equal("ab0fb3c1-f35b-4d18-9c0f-7a4c2f7e1f55", vms[0].Disks[0].DiskId);
        Assert.Equal((15, "55b20c5e-7f8b-49b2-9c70-617eb1545b52"), (vms[0].Nics[0].VlanId, vms[0].Nics[0].DeviceId));
        Assert.Equal("HV02", vms[0].OwnerNode);
        Assert.Equal("passthrough", vms[1].Disks[0].Kind);
        Assert.Equal((true, 1L << 30, 16L << 30), (vms[0].DynamicMemory, vms[0].MemoryMinimumBytes, vms[0].MemoryMaximumBytes));
        Assert.Equal((false, (long?)null), (vms[1].DynamicMemory, vms[1].MemoryMinimumBytes));
        Assert.Contains("$ns = 'root\\virtualization\\v2'", shell.Scripts[0], StringComparison.Ordinal);
        Assert.Contains("$VmId = $null", shell.Scripts[0], StringComparison.Ordinal);
        Assert.Contains("$VmId = 'C75DBAB2-06ED-4DD2-A42E-92B6020A75E6'", shell.Scripts[1], StringComparison.Ordinal);
        Assert.Equal(2, one.Count);
    }

    [Fact]
    public async Task A_checkpoint_reports_its_frozen_files_with_their_rct_ids_and_says_when_it_is_only_crash_consistent()
    {
        const string frozen0 = @"C:\VMs\app01\app01.vhdx";
        const string frozen1 = @"C:\VMs\app01\data_5E1A.avhdx";
        var shell = new FakePowerShell().On("CreateSnapshot", JsonSerializer.Serialize(new
        {
            SnapshotId = "Microsoft:5F0C7F3B-6C49-4B4C-9E0A-1B2C3D4E5F60",
            Consistency = 2,
            Warning = "Recovery checkpoint of app01 on HV01 failed: the guest's backup integration service did not answer",
            Named = false,
            Disks = new object[]
            {
                new { Key = "scsi0:0", Chain = new[] { frozen0 }, VirtualSize = 42949672960L, DiskId = "AB0FB3C1-F35B-4D18-9C0F-7A4C2F7E1F55" },
                new { Key = "scsi0:1", Chain = new[] { frozen1, @"C:\VMs\app01\data.vhdx" }, VirtualSize = 10737418240L, DiskId = "11111111-2222-3333-4444-555555555555" },
            },
        }));
        var disks = new FakeVirtualDisks();
        disks.States[frozen0] = (true, "rctX:ab0fb3c1:f35b:4d18:9c0f:7a4c2f7e1f55:00000022");
        var log = new List<string>();
        var host = new WindowsHyperVHost(shell.Runner, disks, log.Add);

        var checkpoint = await host.CheckpointAsync("C75DBAB2-06ED-4DD2-A42E-92B6020A75E6", 1, "backdafuckup 'nightly'", Ct);

        Assert.Equal(2, checkpoint.Consistency);
        Assert.Contains("integration service", checkpoint.Warning, StringComparison.Ordinal);
        Assert.Equal("rctX:ab0fb3c1:f35b:4d18:9c0f:7a4c2f7e1f55:00000022", checkpoint.Disks[0].RctId);
        Assert.True(checkpoint.Disks[0].Tracking);
        Assert.Equal("ab0fb3c1-f35b-4d18-9c0f-7a4c2f7e1f55", checkpoint.Disks[0].DiskId);

        // No tracking state for the second disk: read in full each time, and the log says why.
        Assert.False(checkpoint.Disks[1].Tracking);
        Assert.Null(checkpoint.Disks[1].RctId);
        Assert.Contains(log, l => l.Contains(frozen1, StringComparison.Ordinal) && l.Contains("read in full", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("keeps the name Hyper-V gave it", StringComparison.Ordinal));

        var script = Assert.Single(shell.Scripts);
        Assert.Contains("$VmId = 'C75DBAB2-06ED-4DD2-A42E-92B6020A75E6'; $Level = 1; $Name = 'backdafuckup ''nightly'''", script, StringComparison.Ordinal);
        Assert.Contains("$in.SnapshotType = 32768", script, StringComparison.Ordinal);
        Assert.Contains("$ssd.GuestBackupType = 2", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_on_the_host_throws_its_message_and_an_unexpected_answer_is_named()
    {
        var shell = new FakePowerShell()
            .On("ConvertToReferencePoint", "No recovery checkpoint Microsoft:X on HV01.", code: 1)
            .On("Msvm_VirtualSystemReferencePoint |", "not json at all");
        var host = new WindowsHyperVHost(shell.Runner, new FakeVirtualDisks(), _ => { });

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConvertToReferencePointAsync("Microsoft:X", Ct));
        Assert.Equal("No recovery checkpoint Microsoft:X on HV01.", refused.Message);

        var garbled = await Assert.ThrowsAsync<InvalidDataException>(() => host.ArtifactsAsync(Ct));
        Assert.Contains("not json at all", garbled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_new_vms_id_is_found_between_warnings_and_powershells_stderr_records_which_are_logged()
    {
        // As Add-ClusterVirtualMachineRole may answer: a warning line, the id, then PowerShell's CLIXML from stderr.
        var shell = new FakePowerShell().On("New-VM",
            "warning: There were issues while creating the clustered role that may prevent it from starting.\nwarning: Report file location: C:\\Windows\\Cluster\\Reports\\x.htm\n" +
            "WARNING: something a cmdlet wrote itself\n9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01\n" +
            "#< CLIXML\n<Objs Version=\"1.1.0.1\"><S S=\"warning\">Report file location: C:\\Windows\\Cluster\\Reports\\x.htm</S></Objs>");
        var logged = new List<string>();
        var host = new WindowsHyperVHost(shell.Runner, new FakeVirtualDisks(), logged.Add);
        var definition = new HyperVVmDefinition("app01", @"C:\ClusterStorage\Volume1", 2, 2, 4L << 30, true, null, [], [], true, null);

        var defined = await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.DefineVm, Define = definition }, Ct);
        Assert.Equal("9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01", defined.VmId);
        Assert.Equal(["There were issues while creating the clustered role that may prevent it from starting.", @"Report file location: C:\Windows\Cluster\Reports\x.htm"], defined.Warnings);
        Assert.Contains(logged, l => l.StartsWith("Hyper-V script wrote to stderr: #< CLIXML", StringComparison.Ordinal) && l.Contains("Report file location", StringComparison.Ordinal));

        // No id at all: the error names what came back.
        shell.Rules.Clear();
        shell.On("New-VM", "WARNING: something else");
        var none = await Assert.ThrowsAsync<InvalidDataException>(() => HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.DefineVm, Define = definition }, Ct));
        Assert.Contains("answered \"WARNING: something else\"", none.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_vm_is_defined_from_its_definition_and_the_module_runs_the_servers_commands()
    {
        var shell = new FakePowerShell()
            .On("New-VM", "9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01")
            .On("Stop-VM", string.Empty);
        var disks = new FakeVirtualDisks();
        var host = new WindowsHyperVHost(shell.Runner, disks, _ => { });
        var definition = new HyperVVmDefinition("app01 (Jane's copy)", @"C:\ClusterStorage\Volume1", 2, 2, 4L << 30, true, null,
            [new HyperVDiskDefinition("scsi0:0", "SCSI", 0, 0, @"C:\ClusterStorage\Volume1\app01\app01.vhdx")], [new HyperVNicDefinition("Network Adapter", null, "LAN", 15, "55b20c5e-7f8b-49b2-9c70-617eb1545b52")], true, null);

        var defined = await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.DefineVm, Define = definition }, Ct);
        Assert.Equal("9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01", defined.VmId);
        // The definition travels as JSON in a single-quoted string; the serializer escapes the apostrophe itself.
        Assert.Contains("$Definition = '{\"Name\":\"app01 (Jane\\u0027s copy)\"", shell.Scripts[0], StringComparison.Ordinal);
        Assert.Contains("Add-ClusterVirtualMachineRole", shell.Scripts[0], StringComparison.Ordinal);
        // The adapter is added with the device id the guest knows it by.
        Assert.Contains("\"DeviceId\":\"55b20c5e-7f8b-49b2-9c70-617eb1545b52\"", shell.Scripts[0], StringComparison.Ordinal);
        Assert.Contains("$port.VirtualSystemIdentifiers = @(\"{$($n.DeviceId)}\")", shell.Scripts[0], StringComparison.Ordinal);

        await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.SetState, VmId = defined.VmId, State = HyperVStates.Shutdown }, Ct);
        Assert.Contains("$State = 'shutdown'", shell.Scripts[1], StringComparison.Ordinal);

        var changes = await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.QueryChanges, Path = @"C:\VMs\a.vhdx", RctId = "rctX:1", Length = 1 << 20 }, Ct);
        Assert.Equal([new HyperVRange(0, 4096)], changes.Changes!.Ranges);
        Assert.Equal([@"C:\VMs\a.vhdx rctX:1 1048576"], disks.Queries);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.Checkpoint }, Ct));
        Assert.Equal("checkpoint without vmId", missing.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HyperVModule.RunAsync(host, new HyperVCommand { Op = "format-c" }, Ct));
    }

    [Fact]
    public async Task Only_vhdx_files_by_their_full_path_open_and_a_new_one_never_replaces_a_file()
    {
        var folder = Directory.CreateTempSubdirectory("hv-open-").FullName;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => VhdxDevices.OpenAsync(Path.Combine(folder, "boot.ini"), null, false, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => VhdxDevices.OpenAsync("relative.vhdx", null, false, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => VhdxDevices.OpenAsync(Path.Combine(folder, "new.avhdx"), new VhdxCreateRequest(1 << 20, Guid.NewGuid()), false, Ct));

            var path = Path.Combine(folder, "sub", "new.vhdx");
            using (var device = await VhdxDevices.OpenAsync(path, new VhdxCreateRequest(8 << 20, Guid.NewGuid()), false, Ct))
            {
                Assert.False(device.ReadOnly);
                await device.WriteZeroesAsync(0, 3 << 20, Ct);
                await device.WriteAsync(4 << 20, new byte[] { 1, 2, 3, 4 }.AsMemory(), Ct);
                await ((ICompletingDevice)device).CompleteAsync(Ct);
            }

            await Assert.ThrowsAsync<IOException>(() => VhdxDevices.OpenAsync(path, new VhdxCreateRequest(8 << 20, Guid.NewGuid()), false, Ct));

            // In place (a quick rollback): writes go into the file as it is, zeros as data; nothing is read through it.
            using (var update = await VhdxDevices.OpenAsync(path, null, true, Ct))
            {
                Assert.False(update.ReadOnly);
                await update.WriteAsync(6 << 20, new byte[512].AsMemory(), Ct);
                await update.WriteAsync(4 << 20, Enumerable.Repeat((byte)9, 512).ToArray().AsMemory(), Ct);
                await update.WriteZeroesAsync(4 << 20, 512, Ct);
                await update.WriteAsync(5 << 20, Enumerable.Repeat((byte)7, 512).ToArray().AsMemory(), Ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => update.ReadAsync(0, new byte[512], Ct).AsTask());
                await ((ICompletingDevice)update).CompleteAsync(Ct);
            }

            using var reader = await VhdxDevices.OpenAsync(path, null, false, Ct);
            Assert.True(reader.ReadOnly);
            var back = new byte[4];
            await reader.ReadAsync(4 << 20, back, Ct);
            Assert.Equal(new byte[4], back);
            await reader.ReadAsync(5 << 20, back, Ct);
            Assert.Equal(new byte[] { 7, 7, 7, 7 }, back);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_safety_checkpoint_names_the_files_the_vm_goes_on_with_and_tracking_is_reset_only_on_a_disk_of_the_vm()
    {
        var shell = new FakePowerShell()
            .On("Checkpoint-VM", """{"SnapshotId":"5c1e7a90-0d2b-4c55-9b0e-2f7a3c1d4e01","Consistency":2,"Warning":null,"Named":true,"Disks":[{"Key":"scsi0:0","Chain":["D:\\vm\\app.vhdx"],"VirtualSize":1073741824,"DiskId":"{6B4D0C2A-1111-4C3E-9C55-0A1B2C3D4E5F}","Current":"D:\\vm\\app_5C1E7A90-0D2B-4C55-9B0E-2F7A3C1D4E01.avhdx"}]}""")
            .On("$Apply = $false", "pending");
        var disks = new FakeVirtualDisks();
        var log = new List<string>();
        var host = new WindowsHyperVHost(shell.Runner, disks, log.Add);

        var checkpoint = await host.SafetyCheckpointAsync("vm-1", "backdafuckup rollback safety checkpoint", Ct);
        var disk = Assert.Single(checkpoint.Disks);
        Assert.Equal(("5c1e7a90-0d2b-4c55-9b0e-2f7a3c1d4e01", @"D:\vm\app.vhdx", "6b4d0c2a-1111-4c3e-9c55-0a1b2c3d4e5f"), (checkpoint.SnapshotId, disk.Chain[0], disk.DiskId));
        Assert.Equal(@"D:\vm\app_5C1E7A90-0D2B-4C55-9B0E-2F7A3C1D4E01.avhdx", disk.Current);
        Assert.Contains("$Name = 'backdafuckup rollback safety checkpoint'", shell.Scripts[^1], StringComparison.Ordinal);

        // Removing waits for the merge; "pending" means Hyper-V still merges in the background.
        Assert.True(await host.RemoveCheckpointAsync("vm-1", checkpoint.SnapshotId, Ct));

        // The reset runs only after the script confirmed the VM is off and the file is one of its disks.
        await host.ResetTrackingAsync("vm-1", disk.Current!, Ct);
        Assert.Contains("$Path = 'D:\\vm\\app_5C1E7A90-0D2B-4C55-9B0E-2F7A3C1D4E01.avhdx'", shell.Scripts[^1], StringComparison.Ordinal);
        Assert.Equal([disk.Current!], disks.Resets);
        Assert.Contains(log, l => l.Contains("its RCT id is now rctX:9f2c:00000001", StringComparison.Ordinal));

        shell.Rules.Insert(0, ("$Path = 'D:\\other.vhdx'", 1, "D:\\other.vhdx is not a disk of app."));
        await Assert.ThrowsAnyAsync<Exception>(() => host.ResetTrackingAsync("vm-1", @"D:\other.vhdx", Ct));
        Assert.Single(disks.Resets);
    }
}
