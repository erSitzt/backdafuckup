using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Data;
using Backdafuckup.Testing;
using Backdafuckup.Testing.HyperV;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// A Hyper-V VM's UEFI variables and vTPM (spec 2026-12-14-1553, D, spike H6) through the server and the real host agent
/// with its module on a fake host: saved from the recovery checkpoint's guest state file, written back into a new VM before
/// its first start, imported with the checkpoint's configuration to keep a vTPM where the original's guardian is, a new
/// vTPM where it is not, and restore points without them restored as before.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_hyperv_vms_uefi_variables_come_back_byte_for_byte_its_vtpm_where_the_guardian_is_a_new_one_where_not_and_a_point_without_them_as_before()
    {
        var client = await SignedInClientAsync();
        var volume = Path.Combine(_root, "hyperv", "hv01");
        var host = new FakeHyperVHost("HV01", volume);
        var plain = host.AddVm("app03", 8L << 20);
        var sealedVm = host.AddVm("app04", 8L << 20);
        host.Write(plain.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));
        host.Write(sealedVm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));
        // As large as on a real host: 4 MiB, in pieces through the host agent.
        plain.GuestState = RandomNumberGenerator.GetBytes(4 << 20);
        // Its vTPM is sealed by a guardian this host holds (that of a host it moved from).
        const string guardian = "local guardian of HV00";
        host.Guardians.Add(guardian);
        sealedVm.EnableTpm();
        sealedVm.KeyProtector = guardian;
        var sealedDisk = sealedVm.Disk("scsi0:0").Read(0, 8 << 20);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [host], "hv01", stop.Token);
        try
        {
            Assert.Contains(ProxyAgentProtocol.CapabilityHyperVGuestState, (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Name == "hv01").Capabilities);
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V UEFI", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(plain.Id).ToString("D"), "app03"), new JobObjectDto(Guid.Parse(sealedVm.Id).ToString("D"), "app04")], RetryCount = 0,
            }, Ct));
            var backup = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(backup.Log, l => l.StartsWith("Info: app03: UEFI variables (Secure Boot keys, boot entries) of app03 saved from its recovery checkpoint on HV01: its guest state file ",
                StringComparison.Ordinal) && l.Contains(".vmgs (4 MiB), with its configuration and runtime state ", StringComparison.Ordinal));
            Assert.Contains(backup.Log, l => l.StartsWith("Info: app04: UEFI variables (Secure Boot keys, boot entries) and vTPM of app04 saved", StringComparison.Ordinal));
            var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!;
            var plainPoint = await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{points.Single(p => p.VmName == "app03").Id}", Ct);
            var sealedPoint = await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{points.Single(p => p.VmName == "app04").Id}", Ct);
            Assert.Equal(new RestorePointFirmwareStateDto(true, "hyperv-vmgs", 4 << 20, false, false, null), plainPoint!.FirmwareState);
            Assert.Equal(new RestorePointFirmwareStateDto(true, "hyperv-vmgs", sealedVm.GuestState.Length, false, true, null), sealedPoint!.FirmwareState);
            var plainState = plain.GuestState;
            var sealedState = sealedVm.GuestState;
            var endorsementKey = sealedVm.EndorsementKey;
            // After the backup both write their UEFI variables: a restore brings the backed-up ones back.
            plain.GuestState = RandomNumberGenerator.GetBytes(4 << 20);
            sealedVm.GuestState = RandomNumberGenerator.GetBytes(1 << 20);

            // Without a vTPM: a new VM as before, its guest state file the backup's, byte for byte, before its first start.
            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = plainPoint.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app03-copy", PowerOn = true });
            var copied = host.Vm("app03-copy");
            Assert.Equal(plainState, copied.GuestState);
            Assert.Equal(("running", 1, false, false), (copied.State, copied.Starts, copied.Imported, copied.Tpm));
            Assert.Contains(copy.Log, l => l.Contains("on HV01 from the backed-up configuration of app03;", StringComparison.Ordinal));
            Assert.Contains("Info: app03: UEFI variables of app03-copy (Secure Boot keys, boot entries) restored: the guest state file of the backup (4 MiB) replaced the new VM's before its first start.",
                copy.Log);
            Assert.Contains($"restore-guest-state {copied.Id}", host.Calls);
            Assert.Empty(Directory.GetDirectories(volume, "backdafuckup-guest-state-*", SearchOption.AllDirectories));

            // With a vTPM, on a host that holds the original's guardian: the checkpoint's configuration is imported with a new
            // id, and the VM keeps its vTPM (the same endorsement key); disks, adapters and name are the restore's.
            var imported = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = sealedPoint.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app04-copy", PowerOn = true });
            var twin = host.Vm("app04-copy");
            var twinFolder = Path.Combine(volume, "app04-copy");
            Assert.Contains(imported.Log, l => l.Contains(
                $"on HV01 by importing the configuration of app04's recovery checkpoint from the backup (with a new VM id); its files are in {twinFolder}.", StringComparison.Ordinal));
            Assert.Contains(imported.Log, l => l.StartsWith("Info: app04: The vTPM of app04-copy keeps its contents (the original's key protector unwraps on HV01)", StringComparison.Ordinal));
            Assert.DoesNotContain(imported.Log, l => l.StartsWith("Warning:", StringComparison.Ordinal));
            Assert.Equal((true, true, guardian, endorsementKey), (twin.Imported, twin.Tpm, twin.KeyProtector, twin.EndorsementKey));
            Assert.Equal(sealedState, twin.GuestState);
            Assert.NotEqual(sealedVm.Id, twin.Id);
            Assert.NotEqual(sealedVm.BiosGuid, twin.BiosGuid);
            Assert.Equal(("running", twinFolder), (twin.State, twin.Folder));
            Assert.True(twin.Disk("scsi0:0").Read(0, 8 << 20).AsSpan().SequenceEqual(sealedDisk), "the imported VM's disk differs");
            Assert.Equal(sealedVm.Nics[0].DeviceId, Assert.Single(twin.Nics).DeviceId);
            Assert.Empty(Directory.GetDirectories(volume, "backdafuckup-guest-state-*", SearchOption.AllDirectories));

            // The host no longer holds the guardian (rebuilt since): the test start is refused, and the restore falls back to a
            // new VM with the backed-up UEFI variables and a new, empty vTPM, and says what is lost.
            host.Guardians.Remove(guardian);
            var fallback = await RestoreVsphereAsync(client,
                new RestoreRequestDto { RestorePointId = sealedPoint.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app04-new", PowerOn = true }, "Warning");
            var fresh = host.Vm("app04-new");
            Assert.Contains("import-refused app04-new", host.Calls);
            Assert.Contains($"restore-guest-state {fresh.Id} new-key-protector", host.Calls);
            Assert.Equal((false, true, host.LocalGuardian, "running"), (fresh.Imported, fresh.Tpm, fresh.KeyProtector, fresh.State));
            Assert.NotEqual(endorsementKey, fresh.EndorsementKey);
            Assert.Equal(sealedState, fresh.GuestState);
            Assert.Contains(fallback.Log, l => l.Contains("on HV01 from the backed-up configuration of app04;", StringComparison.Ordinal));
            Assert.Contains(fallback.Log, l => l.StartsWith(
                "Warning: app04: The vTPM of app04-new comes back without its contents: the original's key protector does not unwrap on HV01, which does not hold its guardian (Hyper-V refused a test start",
                StringComparison.Ordinal) && l.Contains(FakeHyperVHost.UnwrapRefusal, StringComparison.Ordinal)
                && l.Contains("BitLocker in the guest may ask for its recovery key at the first start", StringComparison.Ordinal));
            Assert.Empty(Directory.GetDirectories(volume, "backdafuckup-guest-state-*", SearchOption.AllDirectories));

            // A backup that cannot read the guest state file: a warning, the disks are backed up all the same, and the restore
            // point restores as one from before guest state files did.
            var again = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V UEFI lost", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(plain.Id).ToString("D"), "app03")], RetryCount = 0,
            }, Ct));
            host.FailNext[HyperVOps.GuestState] = new InvalidOperationException("The process cannot access the file because it is being used by another process.");
            var warned = await RunVsphereJobAsync(client, again.Id, "Warning");
            Assert.Contains(warned.Log, l => l.StartsWith("Warning: app03: The UEFI variables (Secure Boot keys, boot entries) and vTPM of app03 could not be read from its recovery checkpoint on HV01: ",
                StringComparison.Ordinal) && l.Contains("being used by another process", StringComparison.Ordinal));
            var without = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={again.Id}", Ct))!);
            Assert.Equal(new RestorePointFirmwareStateDto(false, null, 0, false, false, null), (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{without.Id}", Ct))!.FirmwareState);
            var old = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = without.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app03-old", PowerOn = true });
            var plainOld = host.Vm("app03-old");
            Assert.Contains("Info: app03: The restore point of app03 holds no UEFI variables (backed up before they were saved, or they could not be read then): " +
                            "app03-old gets fresh ones from its Secure Boot template, as before.", old.Log);
            Assert.DoesNotContain($"restore-guest-state {plainOld.Id}", host.Calls);
            Assert.NotEqual(plain.GuestState, plainOld.GuestState);
            Assert.Equal("running", plainOld.State);

            await using var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct);
            Assert.Empty(db.Artifacts.Where(a => a.Kind.StartsWith("hyperv-") && a.State != Backdafuckup.Core.Operations.ArtifactState.Done).ToList());
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task Without_its_guest_state_a_hyperv_vm_whose_boot_manager_needs_the_2023_ca_comes_back_with_secure_boot_off_on_a_host_before_2025()
    {
        var client = await SignedInClientAsync();
        var volume = Path.Combine(_root, "hyperv", "hv01");
        // Windows Server 2022: its Secure Boot templates are taken to lack the Windows UEFI CA 2023.
        var host = new FakeHyperVHost("HV01", volume) { OsVersion = "10.0.20348" };
        const long Size = 64L << 20;
        var vm = host.AddVm("app05", Size);
        host.Write(vm.Id, "scsi0:0", 0, TestBootManagers.EfiDisk(Size, ("EFI/Microsoft/Boot/bootmgfw.efi", TestBootManagers.Signed(BootManagerSigner.WindowsUefiCa2023))));
        // A vTPM sealed by a guardian this host does not hold.
        var sealedVm = host.AddVm("app06", 8L << 20);
        sealedVm.EnableTpm();
        sealedVm.KeyProtector = "local guardian of HV09";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (connection, repository, running) = await StartHyperVAsync(client, [host], "hv01", stop.Token);
        try
        {
            async Task<RestorePointDto> BackUpAsync(string name, FakeVm source, string expected)
            {
                var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
                {
                    Name = $"Hyper-V {name}", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                    Objects = [new JobObjectDto(Guid.Parse(source.Id).ToString("D"), source.Name)], RetryCount = 0,
                }, Ct));
                await RunVsphereJobAsync(client, job.Id, expected);
                return Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
            }

            // A restore point without the guest state: the new VM starts with the host's template, so Secure Boot goes off.
            host.FailNext[HyperVOps.GuestState] = new InvalidOperationException("The process cannot access the file because it is being used by another process.");
            var point = await BackUpAsync("without guest state", vm, "Warning");
            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app05-copy", PowerOn = true },
                "Warning");
            Assert.False(host.Vm("app05-copy").Defined!.SecureBoot);
            Assert.Contains(copy.Log, l => l.Contains(@"The UEFI boot manager of the restore point, \EFI\Microsoft\Boot\bootmgfw.efi on disk ", StringComparison.Ordinal) &&
                                           l.Contains("is signed by Windows UEFI CA 2023.", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains(
                @"app05-copy gets Secure Boot off: its boot manager \EFI\Microsoft\Boot\bootmgfw.efi (disk ", StringComparison.Ordinal) && l.Contains(
                "is signed by the Windows UEFI CA 2023, which the Secure Boot templates of HV01 (Windows 10.0.20348, older than Windows Server 2025) lack.", StringComparison.Ordinal));

            // A boot manager signed by the 2011 CA starts with any template: Secure Boot stays on.
            host.Write(vm.Id, "scsi0:0", 0, TestBootManagers.EfiDisk(Size, ("EFI/Microsoft/Boot/bootmgfw.efi", TestBootManagers.Signed(BootManagerSigner.WindowsProductionPca2011))));
            host.FailNext[HyperVOps.GuestState] = new InvalidOperationException("The process cannot access the file because it is being used by another process.");
            point = await BackUpAsync("signed by 2011", vm, "Warning");
            // The host has too little memory to start it: the restore is complete all the same, with a warning.
            host.FailNext[HyperVOps.SetState] = new InvalidOperationException("'app05-second' failed to start. Not enough memory in the system to start the virtual machine.");
            var second = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app05-second", PowerOn = true },
                "Warning");
            Assert.True(host.Vm("app05-second").Defined!.SecureBoot);
            Assert.Equal("off", host.Vm("app05-second").State);
            Assert.Contains(second.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains(
                "The restored VM app05-second is complete, but it did not start on Hyper-V host HV01: ", StringComparison.Ordinal) && l.Contains(
                "Not enough memory in the system to start the virtual machine", StringComparison.Ordinal) && l.Contains("Start it yourself once the cause is fixed", StringComparison.Ordinal));
            Assert.DoesNotContain(second.Log, l => l.Contains("gets Secure Boot off", StringComparison.Ordinal));

            // The test start of the import fails for another reason than the key protector: the VM is imported with its vTPM, with a warning.
            var sealedPoint = await BackUpAsync("vTPM", sealedVm, "Succeeded");
            host.TestStartFailure = "'app06-copy (key protector test)' failed to start. Not enough memory in the system to start the virtual machine.";
            var imported = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = sealedPoint.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app06-copy" },
                "Warning");
            Assert.True(host.Vm("app06-copy").Imported);
            Assert.Contains(imported.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains(
                "The test start of a copy of app06-copy without disks on HV01 failed for another reason than its key protector ('app06-copy (key protector test)' failed to start. " +
                "Not enough memory in the system to start the virtual machine.): the VM is imported with its vTPM anyway", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_hyperv_vm_runs_instantly_with_its_backed_up_uefi_variables_and_a_vtpm_source_gets_a_new_empty_vtpm()
    {
        var client = await SignedInClientAsync();
        var volume = Path.Combine(_root, "hyperv", "hv01");
        var host = new FakeHyperVHost("HV01", volume);
        var vm = host.AddVm("web02", 8L << 20);
        host.Write(vm.Id, "scsi0:0", 0, RandomNumberGenerator.GetBytes(1 << 20));
        vm.EnableTpm();
        var storage = $"HV01|{volume}";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await _factory!.Services.GetRequiredService<Backdafuckup.Server.Agents.AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var (running, instant, _, _) = await StartInstantHostAgentAsync(client, host, Path.Combine(_root, "hv01-agent"), stop.Token);
        try
        {
            var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
            {
                Kind = "HyperV", DisplayName = "Lab Hyper-V", Address = "hv01", UserName = "LAB\\backup", Password = "secret",
            }, Ct));
            var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "Hyper-V instant UEFI", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(Guid.Parse(vm.Id).ToString("D"), "web02")], RetryCount = 0,
            }, Ct));
            await RunVsphereJobAsync(client, job.Id);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
            var backedUp = vm.GuestState;
            vm.GuestState = RandomNumberGenerator.GetBytes(1 << 20);

            // The VM is defined around the presented disks: its UEFI variables come back before it starts, its vTPM new and empty.
            var started = await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = connection.Id, HostId = "HV01", StorageId = storage, Vms = [new InstantRecoveryVmRequestDto(point.Id, "web02-instant")],
            }, Ct));
            await WaitForRecoveryAsync(started.SessionId, InstantRecoveryState.Running);
            var copy = host.Vm("web02-instant");
            Assert.Equal(backedUp, copy.GuestState);
            Assert.Equal(("running", 1, false, true, host.LocalGuardian), (copy.State, copy.Starts, copy.Imported, copy.Tpm, copy.KeyProtector));
            Assert.NotEqual(vm.EndorsementKey, copy.EndorsementKey);
            Assert.Contains($"restore-guest-state {copy.Id} new-key-protector", host.Calls);
            await Until(async () => (await SessionLogAsync(client, started.SessionId)).Any(l => l.Contains("Instant recovery running", StringComparison.Ordinal)));
            var log = await SessionLogAsync(client, started.SessionId);
            Assert.Contains(log, l => l.StartsWith("Warning: The vTPM of web02-instant comes back without its contents: an instant recovery creates the VM around the presented disks",
                StringComparison.Ordinal) && l.Contains("its UEFI variables (Secure Boot keys, boot entries) are restored", StringComparison.Ordinal));
            Assert.Empty(Directory.GetDirectories(volume, "backdafuckup-guest-state-*", SearchOption.AllDirectories));

            (await client.PostAsync($"/api/instant-recoveries/{started.SessionId}/stop", null, Ct)).EnsureSuccessStatusCode();
            await WaitForRecoveryAsync(started.SessionId, InstantRecoveryState.Stopped);
            Assert.Throws<InvalidOperationException>(() => host.Vm("web02-instant"));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
            await instant.DisposeAsync();
        }
    }
}
