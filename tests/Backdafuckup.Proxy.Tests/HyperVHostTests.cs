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

    [Fact]
    public async Task A_checkpoints_guest_state_files_are_named_by_the_host_and_read_read_only_in_pieces_while_hyperv_holds_them()
    {
        var folder = Directory.CreateTempSubdirectory("hv-gs-read-").FullName;
        try
        {
            const string id = "6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21";
            var snapshots = Directory.CreateDirectory(Path.Combine(folder, "app01", "Snapshots")).FullName;
            var vmgs = new byte[(512 * 1024) + 100];
            new Random(3).NextBytes(vmgs);
            await File.WriteAllBytesAsync(Path.Combine(snapshots, $"{id}.vmgs"), vmgs, Ct);
            await File.WriteAllTextAsync(Path.Combine(snapshots, $"{id}.vmcx"), "configuration", Ct);
            var shell = new FakePowerShell().On("$snap.GuestStateFile", JsonSerializer.Serialize(new
            {
                Configuration = Path.Combine(snapshots, $"{id}.vmcx"), GuestState = Path.Combine(snapshots, $"{id}.vmgs"), RuntimeState = (string?)null, Tpm = true,
            }));
            var host = new WindowsHyperVHost(shell.Runner, new FakeVirtualDisks(), _ => { });

            var state = (await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.GuestState, SnapshotId = $"Microsoft:{id}" }, Ct)).GuestState!;

            Assert.Contains($"$SnapshotId = 'Microsoft:{id}'", shell.Scripts[0], StringComparison.Ordinal);
            Assert.True(state.Tpm);
            Assert.Null(state.RuntimeState);
            Assert.Equal([(13L, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("configuration"u8))), (vmgs.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(vmgs)))],
                state.Files!.Select(f => (f.SizeBytes, f.Sha256)));

            // Hyper-V keeps its files open for writing: the agent reads beside it and never writes.
            await using (new FileStream(state.GuestState, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                var first = (await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.ReadFile, Path = state.GuestState, Offset = 0, Length = 512 * 1024 }, Ct)).Data!;
                var last = (await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.ReadFile, Path = state.GuestState, Offset = 512 * 1024, Length = 512 * 1024 }, Ct)).Data!;
                Assert.Equal(vmgs, first.Concat(last).ToArray());
            }

            // Only guest state files by their full path, and pieces of at most 512 KiB.
            await File.WriteAllTextAsync(Path.Combine(folder, "app01", "app01.vhdx"), "disk", Ct);
            HyperVCommand[] refused =
            [
                new() { Op = HyperVOps.ReadFile, Path = Path.Combine(folder, "app01", "app01.vhdx"), Offset = 0, Length = 4 },
                new() { Op = HyperVOps.ReadFile, Path = Path.Combine("app01", "Snapshots", $"{id}.vmgs"), Offset = 0, Length = 4 },
                new() { Op = HyperVOps.ReadFile, Path = Path.Combine(snapshots, "..", "Snapshots", $"{id}.vmgs"), Offset = 0, Length = 4 },
                new() { Op = HyperVOps.ReadFile, Path = state.GuestState, Offset = 0, Length = (512 * 1024) + 1 },
            ];
            foreach (var command in refused)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => HyperVModule.RunAsync(host, command, Ct));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Guest_state_files_are_staged_only_as_new_files_of_a_staging_folder_piece_after_piece_and_only_staging_folders_are_dropped()
    {
        var folder = Directory.CreateTempSubdirectory("hv-gs-stage-").FullName;
        try
        {
            var host = new WindowsHyperVHost(new FakePowerShell().Runner, new FakeVirtualDisks(), _ => { });
            var staging = Path.Combine(folder, "backdafuckup-guest-state-0a1b2c3d4e5f");
            var file = Path.Combine(staging, "Virtual Machines", "6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21.vmgs");
            Task Write(string path, long offset, byte[] data) =>
                HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.WriteFile, Path = path, Offset = offset, Data = data }, Ct);

            await Write(file, 0, [1, 2, 3]);
            await Write(file, 3, [4, 5]);
            Assert.Equal([1, 2, 3, 4, 5], await File.ReadAllBytesAsync(file, Ct));

            // A file is never replaced, and a piece sent twice or one missing fails.
            await Assert.ThrowsAsync<IOException>(() => Write(file, 0, [9]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Write(file, 3, [9]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Write(file, 7, [9]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Write(file, 5, new byte[(512 * 1024) + 1]));
            Assert.Equal([1, 2, 3, 4, 5], await File.ReadAllBytesAsync(file, Ct));

            // Nowhere but in "Virtual Machines" of a staging folder, and only guest state files.
            foreach (var elsewhere in new[]
                     {
                         Path.Combine(folder, "x.vmgs"), Path.Combine(folder, "Virtual Machines", "x.vmgs"), Path.Combine(staging, "x.vmgs"),
                         Path.Combine(staging, "Virtual Machines", "x.vhdx"), Path.Combine(staging, "Virtual Machines", "..", "Virtual Machines", "x.vmgs"),
                         Path.Combine("backdafuckup-guest-state-1", "Virtual Machines", "x.vmgs"),
                     })
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => Write(elsewhere, 0, [1]));
                Assert.False(File.Exists(elsewhere));
            }

            foreach (var other in new[] { folder, Path.Combine(staging, "Virtual Machines"), Path.Combine(staging, "..") })
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.DropStaging, Path = other }, Ct));
            }

            Assert.True(File.Exists(file));
            await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.DropStaging, Path = staging }, Ct);
            Assert.False(Directory.Exists(staging));
            await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.DropStaging, Path = staging }, Ct);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_new_vms_guest_state_file_is_overwritten_in_place_after_a_new_key_protector_and_before_its_vtpm()
    {
        var folder = Directory.CreateTempSubdirectory("hv-gs-write-").FullName;
        try
        {
            var target = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "app01", "Virtual Machines")).FullName, "9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01.vmgs");
            var staging = Path.Combine(folder, "app01", "backdafuckup-guest-state-0a1b2c3d4e5f");
            var staged = Path.Combine(staging, "Virtual Machines", "6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21.vmgs");
            var shell = new FakePowerShell().On("Enable-VMTPM", string.Empty).On("Set-VMKeyProtector", target);
            var logged = new List<string>();
            var host = new WindowsHyperVHost(shell.Runner, new FakeVirtualDisks(), logged.Add);
            async Task Stage(byte[] content)
            {
                await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.WriteFile, Path = staged, Offset = 0, Data = content }, Ct);
            }

            await File.WriteAllBytesAsync(target, Enumerable.Repeat((byte)0xEE, 4096).ToArray(), Ct);
            await Stage([1, 2, 3]);
            await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.RestoreGuestState, VmId = "9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01", Path = staged, NewKeyProtector = true }, Ct);

            // The new VM's own file, shorter now, and the staging folder is gone.
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(target, Ct));
            Assert.False(Directory.Exists(staging));
            Assert.Equal(2, shell.Scripts.Count);
            Assert.Contains("$VmId = '9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01'; $NewKeyProtector = $true", shell.Scripts[0], StringComparison.Ordinal);
            Assert.Contains("if ([string]$vm.State -ne 'Off')", shell.Scripts[0], StringComparison.Ordinal);
            Assert.Contains("if ($NewKeyProtector) { Set-VMKeyProtector -VM $vm -NewLocalKeyProtector }", shell.Scripts[0], StringComparison.Ordinal);
            Assert.Contains("Enable-VMTPM -VM $vm", shell.Scripts[1], StringComparison.Ordinal);
            Assert.Contains(logged, l => l.Contains($"the guest state file {target}", StringComparison.Ordinal) && l.Contains("after a new local key protector", StringComparison.Ordinal));

            // Without a vTPM: no key protector, no vTPM.
            shell.Scripts.Clear();
            await Stage([4, 5, 6, 7]);
            await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.RestoreGuestState, VmId = "9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01", Path = staged }, Ct);
            Assert.Equal([4, 5, 6, 7], await File.ReadAllBytesAsync(target, Ct));
            Assert.Single(shell.Scripts);
            Assert.Contains("$NewKeyProtector = $false", shell.Scripts[0], StringComparison.Ordinal);

            // A host answer that names no guest state file leaves every file alone; the staging goes all the same.
            shell.Scripts.Clear();
            shell.Rules.Clear();
            shell.On("Set-VMKeyProtector", Path.Combine(folder, "app01", "app01.vhdx"));
            await Stage([8]);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.RestoreGuestState, VmId = "9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01", Path = staged }, Ct));
            Assert.Equal([4, 5, 6, 7], await File.ReadAllBytesAsync(target, Ct));
            Assert.False(Directory.Exists(staging));

            // Only a staged file, before any script runs.
            shell.Scripts.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.RestoreGuestState, VmId = "9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01", Path = target }, Ct));
            Assert.Empty(shell.Scripts);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_vm_is_imported_from_the_staged_files_after_a_test_start_and_a_refused_test_start_is_the_answer()
    {
        var folder = Directory.CreateTempSubdirectory("hv-gs-import-").FullName;
        try
        {
            var staging = Path.Combine(folder, "app01", "backdafuckup-guest-state-0a1b2c3d4e5f");
            var configuration = Path.Combine(staging, "Virtual Machines", "6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21.vmcx");
            var shell = new FakePowerShell().On("Compare-VM", """{"VmId":"9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01","Warnings":["The role could not be started."]}""");
            var host = new WindowsHyperVHost(shell.Runner, new FakeVirtualDisks(), _ => { });
            var definition = new HyperVVmDefinition("app01 (restored)", Path.Combine(folder, "app01"), 2, 2, 4L << 30, true, null,
                [new HyperVDiskDefinition("scsi0:0", "SCSI", 0, 0, Path.Combine(folder, "app01", "app01.vhdx"))], [new HyperVNicDefinition("Network Adapter", null, "LAN", 15, "55b20c5e-7f8b-49b2-9c70-617eb1545b52")], true, null);
            Task<HyperVResult> Import() => HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.ImportVm, Path = configuration, Define = definition }, Ct);

            await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.WriteFile, Path = configuration, Offset = 0, Data = [1] }, Ct);
            var imported = await Import();

            Assert.Equal("9A3E0C11-7D7A-4F0B-9C55-2E8F1A6B0C01", imported.VmId);
            Assert.Equal(["The role could not be started."], imported.Warnings);
            Assert.False(Directory.Exists(staging));
            var script = shell.Scripts.Single();
            Assert.Contains($"$Configuration = '{configuration}'", script, StringComparison.Ordinal);
            // A copy with a new id; the backup's disks, DVD drives and adapters stay out (the restore attaches its own).
            Assert.Contains("Compare-VM -Path $Configuration -Copy -GenerateNewId -VirtualMachinePath $folder -SnapshotFilePath $folder -SmartPagingFilePath $folder -VhdDestinationPath $folder",
                script, StringComparison.Ordinal);
            Assert.Contains("Get-VMHardDiskDrive -VM $r.VM | Remove-VMHardDiskDrive", script, StringComparison.Ordinal);
            Assert.Contains("Get-VMNetworkAdapter -VM $r.VM | Remove-VMNetworkAdapter", script, StringComparison.Ordinal);
            // The test start comes first, in its own folder, and goes again.
            Assert.True(script.IndexOf("Start-VM -VM $probe", StringComparison.Ordinal) < script.IndexOf("Import-VM -CompatibilityReport (Plan $d.Path)", StringComparison.Ordinal));
            Assert.Contains("Remove-VM -VM $probe -Force", script, StringComparison.Ordinal);
            // Then it is set up as a defined VM is, but keeps the Secure Boot keys it brought.
            Assert.Contains("Rename-VM -VM $vm -NewName $d.Name", script, StringComparison.Ordinal);
            Assert.Contains("elseif ($imported) { }", script, StringComparison.Ordinal);
            Assert.Contains("$port.VirtualSystemIdentifiers = @(\"{$($n.DeviceId)}\")", script, StringComparison.Ordinal);
            Assert.Contains("Add-ClusterVirtualMachineRole", script, StringComparison.Ordinal);

            // Refused: the answer says why, and there is no VM.
            shell.Rules.Clear();
            shell.On("Compare-VM", """{"Refused":"The key protector could not be unwrapped."}""");
            await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.WriteFile, Path = configuration, Offset = 0, Data = [1] }, Ct);
            var refused = await Import();
            Assert.Equal(("The key protector could not be unwrapped.", null), (refused.Refused, refused.VmId));
            Assert.False(Directory.Exists(staging));

            // An answer without an id is not taken for one.
            shell.Rules.Clear();
            shell.On("Compare-VM", """{"VmId":"not-an-id"}""");
            await HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.WriteFile, Path = configuration, Offset = 0, Data = [1] }, Ct);
            await Assert.ThrowsAsync<InvalidDataException>(Import);
            Assert.False(Directory.Exists(staging));

            // Only a staged configuration file.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                HyperVModule.RunAsync(host, new HyperVCommand { Op = HyperVOps.ImportVm, Path = Path.Combine(folder, "app01", "x.vmcx"), Define = definition }, Ct));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
