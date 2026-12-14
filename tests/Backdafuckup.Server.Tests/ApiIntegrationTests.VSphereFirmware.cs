using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Agents;
using Backdafuckup.Testing;
using Backdafuckup.Testing.Vim;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The firmware state of vSphere VMs (spec 2026-12-14-1553, B): the <c>.nvram</c> with the UEFI variables saved with the
/// restore point and written back before the first power-on; an encrypted VM home with its vTPM registered again with
/// the original key (path 1), or given a new vTPM (path 2). Against the fake vSphere.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    private static readonly string[] SecureVmxKeys = ["encryption.keySafe", "encryption.data", "vtpm.present", "vtpm.ekCSR", "vtpm.ekCRT"];

    [Fact]
    public async Task The_uefi_variables_of_a_vsphere_vm_come_back_byte_for_byte_in_a_new_vm_and_in_place_of_the_original()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        var (vmRef, vmId, _) = lab.AddVm("fw01", 8L << 20);
        var nvram = lab.Nvram(vmRef)!;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            var job = await FirmwareJobAsync(client, vcenter, repository, vmId, "fw01");
            var backup = await RunVsphereJobAsync(client, job);
            Assert.Contains(backup.Log, l => l == "Info: fw01: UEFI variables (Secure Boot keys, boot entries) saved from [ds-shared-01] fw01/fw01.nvram (8,192 bytes), not encrypted.");
            Assert.Contains("[ds-shared-01] fw01/fw01.nvram", lab.DatastoreReads);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!);
            var detail = (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{point.Id}", Ct))!;
            Assert.Equal(new RestorePointFirmwareStateDto(true, "vmware-nvram", 8192, false, false, null), detail.FirmwareState);

            // A new VM: the .nvram under the name its nvram option gives, before it is powered on.
            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "fw01-copy", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            });
            var copyVm = lab.FindVm("fw01-copy")!.Value;
            Assert.Equal("[ds-shared-01] fw01-copy/fw01-copy.nvram", lab.NvramPath(copyVm));
            Assert.True(nvram.AsSpan().SequenceEqual(lab.Nvram(copyVm)), "the new VM's .nvram differs from the backed-up one");
            Assert.Contains(copy.Log, l => l.Contains(
                "UEFI variables (Secure Boot keys, boot entries) restored: [ds-shared-01] fw01-copy/fw01-copy.nvram (8,192 bytes) written through ESXi host esx01.corp.example.", StringComparison.Ordinal));
            var put = lab.Events.IndexOf("put [ds-shared-01] fw01-copy/fw01-copy.nvram (8192 bytes)");
            Assert.True(put >= 0 && put < lab.Events.IndexOf("power on fw01-copy"), string.Join(" | ", lab.Events));

            // In place of the original.
            var back = await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.OriginalLocation, ReplaceExisting = true });
            var restored = lab.FindVm("fw01")!.Value;
            Assert.NotEqual(vmRef, restored);
            Assert.True(nvram.AsSpan().SequenceEqual(lab.Nvram(restored)), "the restored VM's .nvram differs from the backed-up one");
            Assert.Contains(back.Log, l => l.Contains("UEFI variables (Secure Boot keys, boot entries) restored", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task An_encrypted_vm_home_with_a_vtpm_comes_back_with_its_original_key_and_its_encrypted_nvram()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        var (vmRef, vmId, _) = lab.AddVm("enc01", 8L << 20);
        lab.EncryptVm(vmRef);
        var nvram = lab.Nvram(vmRef)!;
        var secure = SecureLines(lab.Vmx(vmRef));
        Assert.Equal(SecureVmxKeys, secure.Select(l => l[..l.IndexOf(' ', StringComparison.Ordinal)]));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            var job = await FirmwareJobAsync(client, vcenter, repository, vmId, "enc01");
            var backup = await RunVsphereJobAsync(client, job);
            Assert.Contains(backup.Log, l => l.StartsWith("Info: enc01: UEFI variables (Secure Boot keys, boot entries) saved from [ds-shared-01] enc01/enc01.nvram (24 KB), " +
                                                          "encrypted by key provider native-key-provider", StringComparison.Ordinal));
            Assert.Contains("[ds-shared-01] enc01/enc01.vmx", lab.DatastoreReads);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!);
            var detail = (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{point.Id}", Ct))!;
            Assert.Equal(new RestorePointFirmwareStateDto(true, "vmware-nvram", 24 * 1024, true, true, "native-key-provider"), detail.FirmwareState);

            // Path 1: created and its disks restored as always, then registered again from a .vmx with the five lines.
            lab.AskMovedOrCopied = true;
            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "enc01-copy", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            });
            var vm = lab.FindVm("enc01-copy")!.Value;
            var vmx = lab.Vmx(vm).TrimEnd('\n').Split('\n');
            Assert.Equal(secure, vmx[^5..]);
            Assert.Equal(5, vmx.Count(l => l.StartsWith("encryption.", StringComparison.Ordinal) || l.StartsWith("vtpm.", StringComparison.Ordinal)));
            Assert.True(nvram.AsSpan().SequenceEqual(lab.Nvram(vm)), "the encrypted .nvram differs from the backed-up one");
            Assert.Equal(["unregister enc01-copy", "register enc01-copy encrypted", "answer enc01-copy Moved", "power on enc01-copy"],
                lab.Events.SkipWhile(e => e != "createvm enc01-copy").Where(e => e.StartsWith("unregister", StringComparison.Ordinal) || e.StartsWith("register", StringComparison.Ordinal)
                                                                                 || e.StartsWith("answer", StringComparison.Ordinal) || e.StartsWith("power on", StringComparison.Ordinal)));
            Assert.Equal(("unlocked", lab.TestFolder.Value, lab.ResourcePool.Value, lab.Host.Value),
                (lab.Vcenter.Get(vm, "runtime.cryptoState")?.Value, lab.Vcenter.Get(vm, "parent")?.Value, lab.Vcenter.Get(vm, "resourcePool")?.Value, lab.Vcenter.Get(vm, "runtime.host")?.Value));
            Assert.Contains(lab.Vcenter.Get(vm, "config.hardware.device")!.Elements(), d => d.Attribute(FakeVcenter.Xsi + "type")?.Value == "VirtualTPM");
            Assert.Single(lab.VmDisks(vm));
            Assert.DoesNotContain(lab.Events, e => e.StartsWith("encrypt ", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.Contains("UEFI variables (Secure Boot keys, boot entries) restored with the original key: the VM home of enc01-copy is encrypted by " +
                                                      "key provider native-key-provider again, and its vTPM keeps its contents", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.Contains("vCenter asked whether enc01-copy was moved or copied; answered \"I Moved It\" (it keeps the BIOS UUID and MAC addresses the restore gave it).", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task Without_the_key_an_encrypted_vm_home_gets_a_new_vtpm_and_without_the_privileges_none()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        var (vmRef, vmId, _) = lab.AddVm("enc02", 8L << 20);
        lab.EncryptVm(vmRef);
        var secure = SecureLines(lab.Vmx(vmRef));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            var job = await FirmwareJobAsync(client, vcenter, repository, vmId, "enc02");
            await RunVsphereJobAsync(client, job);
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!);

            // The key provider cannot serve the key: registered locked, so back to the plain .vmx and a new vTPM (path 2).
            // vCenter asks "moved or copied?" after each registration; the VM must not wait on it at its power-on.
            lab.KeysUnavailable = true;
            lab.AskMovedOrCopied = true;
            var locked = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "enc02-new", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            }, "Warning");
            var vm = lab.FindVm("enc02-new")!.Value;
            Assert.Equal(["unregister enc02-new", "register enc02-new locked", "unregister enc02-new", "register enc02-new", "encrypt enc02-new with native-key-provider and a new vTPM",
                "power on enc02-new"], lab.Events.SkipWhile(e => e != "createvm enc02-new").Where(e => e.StartsWith("unregister", StringComparison.Ordinal)
                    || e.StartsWith("register", StringComparison.Ordinal) || e.StartsWith("encrypt", StringComparison.Ordinal) || e.StartsWith("power on", StringComparison.Ordinal)));
            Assert.Equal(2, lab.Events.Count(e => e == "answer enc02-new Moved"));
            Assert.Contains("[ds-shared-01] enc02-new/enc02-new.nvram", lab.DeletedDatastoreFiles);
            Assert.Equal("unlocked", lab.Vcenter.Get(vm, "runtime.cryptoState")?.Value);
            Assert.Contains(lab.Vcenter.Get(vm, "config.hardware.device")!.Elements(), d => d.Attribute(FakeVcenter.Xsi + "type")?.Value == "VirtualTPM");
            var newLines = SecureLines(lab.Vmx(vm));
            Assert.Equal(5, newLines.Count);
            Assert.NotEqual(secure[0], newLines[0]);
            Assert.Contains(locked.Log, l => l.StartsWith("Warning: enc02: The backed-up VM had a vTPM with its VM home encrypted, and key provider native-key-provider could not serve the key of its VM home: " +
                                                          "vCenter registered the VM locked. enc02-new gets a new, empty vTPM, its VM home encrypted by key provider native-key-provider, as before.",
                StringComparison.Ordinal) && l.Contains("BitLocker may ask for its recovery key", StringComparison.Ordinal));

            // vCenter lists only another key provider (not native) as the default: its GenerateKey gives the key.
            lab.KeysUnavailable = false;
            lab.KeyProviders.Clear();
            lab.KeyProviders.Add(("kms-cluster", false, true));
            var other = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "enc02-kms",
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            }, "Warning");
            Assert.StartsWith("kms-cluster/", Assert.Single(lab.GeneratedKeys), StringComparison.Ordinal);
            Assert.Contains("encrypt enc02-kms with kms-cluster and a new vTPM", lab.Events);
            Assert.Contains(other.Log, l => l.Contains("its VM home encrypted by the default key provider kms-cluster (vCenter no longer lists the original native-key-provider)",
                StringComparison.Ordinal));

            // Without the Cryptographer privileges on the folder: no vTPM, the VM stays unencrypted.
            lab.MissingPrivileges.Add($"{lab.TestFolder.Value}:Cryptographer.RegisterVM");
            lab.MissingPrivileges.Add($"{lab.TestFolder.Value}:Cryptographer.Encrypt");
            lab.MissingPrivileges.Add($"{lab.TestFolder.Value}:VirtualMachine.Inventory.Unregister");
            var bare = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "enc02-bare", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            }, "Warning");
            var bareVm = lab.FindVm("enc02-bare")!.Value;
            Assert.Empty(SecureLines(lab.Vmx(bareVm)));
            Assert.Null(lab.Vcenter.Get(bareVm, "config.keyId"));
            Assert.DoesNotContain(lab.Vcenter.Get(bareVm, "config.hardware.device")!.Elements(), d => d.Attribute(FakeVcenter.Xsi + "type")?.Value == "VirtualTPM");
            Assert.Equal("poweredOn", lab.Vcenter.Get(bareVm, "runtime.powerState")?.Value);
            Assert.DoesNotContain(lab.Events, e => e is "unregister enc02-bare" or "encrypt enc02-bare");
            Assert.Contains(bare.Log, l => l.Contains("the account lacks Cryptographer.RegisterVM, VirtualMachine.Inventory.Unregister on VM folder backdafuckup-test, " +
                                                      "which registering an encrypted VM anew needs. " +
                                                      "enc02-bare gets no vTPM and stays unencrypted: the account lacks Cryptographer.Encrypt on it.", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_backup_that_cannot_read_the_nvram_warns_and_its_restore_point_restores_as_before()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        var (vmRef, vmId, _) = lab.AddVm("fw03", 8L << 20);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            // The host refuses the read: a warning, the backup itself is done. Its restore point is as one from before the UEFI variables were saved.
            lab.NvramReadFails = true;
            var job = await FirmwareJobAsync(client, vcenter, repository, vmId, "fw03");
            var backup = await RunVsphereJobAsync(client, job, "Warning");
            Assert.Contains(backup.Log, l => l == "Warning: fw03: The UEFI variables (Secure Boot keys, boot entries) of fw03 are not saved with this restore point: " +
                                                 "ESXi host esx01.corp.example:443 refused to read [ds-shared-01] fw03/fw03.nvram: HTTP 500 Internal Server Error A restore starts the VM with fresh ones.");
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!);
            var detail = (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{point.Id}", Ct))!;
            Assert.Equal(new RestorePointFirmwareStateDto(false, null, 0, false, false, null), detail.FirmwareState);

            lab.NvramReadFails = false;
            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "fw03-copy", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            });
            var vm = lab.FindVm("fw03-copy")!.Value;
            Assert.Null(lab.Nvram(vm));
            Assert.Equal("poweredOn", lab.Vcenter.Get(vm, "runtime.powerState")?.Value);
            Assert.DoesNotContain(lab.Events, e => e.StartsWith("put [ds-shared-01] fw03-copy/", StringComparison.Ordinal) || e.StartsWith("unregister fw03-copy", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.Contains("The restore point holds no UEFI variables (it is older than their backup, or they could not be read then): " +
                                                      "fw03-copy starts with fresh ones, the ESXi defaults.", StringComparison.Ordinal));

            // A VM with a vTPM whose restore point holds no key: it comes back without one, and the log warns.
            lab.EncryptVm(vmRef);
            lab.NvramReadFails = true;
            await RunVsphereJobAsync(client, job, "Warning");
            lab.NvramReadFails = false;
            point = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            Assert.Equal(new RestorePointFirmwareStateDto(false, null, 0, false, true, null), (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{point.Id}", Ct))!.FirmwareState);
            var bare = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "fw03-tpm", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            }, "Warning");
            Assert.DoesNotContain(lab.Vcenter.Get(lab.FindVm("fw03-tpm")!.Value, "config.hardware.device")!.Elements(), d => d.Attribute(FakeVcenter.Xsi + "type")?.Value == "VirtualTPM");
            Assert.Contains(bare.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.EndsWith(
                "fw03 had a vTPM, but the restore point holds neither its UEFI variables nor its key: fw03-tpm comes back without a vTPM. " +
                "BitLocker in the guest may ask for its recovery key at the first start.", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task Without_its_uefi_variables_a_vm_whose_boot_manager_needs_the_2023_ca_comes_back_with_secure_boot_off()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var lab = Vsphere;
        const long Size = 64L << 20;
        var (vmRef, vmId, disks) = lab.AddVm("fw04", Size);
        lab.Vcenter.Set(vmRef, "config.bootOptions.efiSecureBootEnabled", Val.Bool(true));
        lab.Write(disks[0], 0, TestBootManagers.EfiDisk(Size, ("EFI/Microsoft/Boot/bootmgfw.efi", TestBootManagers.Signed(BootManagerSigner.WindowsUefiCa2023))));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository, running) = await StartVsphereAsync(client, stop.Token);
        try
        {
            // A restore point without the UEFI variables (as before their backup): the new VM gets the ESXi defaults.
            lab.NvramReadFails = true;
            var job = await FirmwareJobAsync(client, vcenter, repository, vmId, "fw04");
            await RunVsphereJobAsync(client, job, "Warning");
            var point = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();

            var copy = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "fw04-copy", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            }, "Warning");
            var vm = lab.FindVm("fw04-copy")!.Value;
            // Created with Secure Boot off: no reconfigure, so no privilege of its own.
            Assert.NotEqual("true", lab.Vcenter.Get(vm, "config.bootOptions.efiSecureBootEnabled")?.Value);
            Assert.Null(lab.CreatedConfigs["fw04-copy"].Element(FakeVcenter.Ns + "bootOptions"));
            Assert.Equal(["createvm fw04-copy", "power on fw04-copy"],
                lab.Events.Where(e => e.EndsWith(" fw04-copy", StringComparison.Ordinal) && (e.StartsWith("createvm", StringComparison.Ordinal) ||
                    e.StartsWith("secure boot", StringComparison.Ordinal) || e.StartsWith("power on", StringComparison.Ordinal))));
            Assert.Contains(copy.Log, l => l.Contains(@"The UEFI boot manager of the restore point, \EFI\Microsoft\Boot\bootmgfw.efi on disk Hard disk 1, is signed by Windows UEFI CA 2023.", StringComparison.Ordinal));
            Assert.Contains(copy.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains(
                @"fw04-copy gets Secure Boot off: its boot manager \EFI\Microsoft\Boot\bootmgfw.efi (disk Hard disk 1) is signed by the Windows UEFI CA 2023, " +
                "which the default Secure Boot keys of a new ESXi VM lack", StringComparison.Ordinal));

            // A boot manager signed by the 2011 CA starts with the ESXi defaults: Secure Boot stays on.
            lab.Write(disks[0], 0, TestBootManagers.EfiDisk(Size, ("EFI/Microsoft/Boot/bootmgfw.efi", TestBootManagers.Signed(BootManagerSigner.WindowsProductionPca2011))));
            await RunVsphereJobAsync(client, job, "Warning");
            point = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            // The host refuses the start: the restore is complete all the same, with a warning.
            lab.PowerOnFails = "The available Memory resources in the parent resource pool are insufficient for the operation.";
            var second = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "fw04-second", PowerOn = true,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            }, "Warning");
            lab.PowerOnFails = null;
            Assert.Equal("true", lab.Vcenter.Get(lab.FindVm("fw04-second")!.Value, "config.bootOptions.efiSecureBootEnabled")?.Value);
            Assert.Equal("poweredOff", lab.Vcenter.Get(lab.FindVm("fw04-second")!.Value, "runtime.powerState")?.Value);
            Assert.Contains(second.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains(
                "The restored VM fw04-second is complete, but it did not start on vCenter ", StringComparison.Ordinal) && l.Contains(
                "The available Memory resources in the parent resource pool are insufficient for the operation", StringComparison.Ordinal));
            Assert.Contains(second.Log, l => l.Contains("is signed by Microsoft Windows Production PCA 2011.", StringComparison.Ordinal));
            Assert.DoesNotContain(second.Log, l => l.Contains("gets Secure Boot off", StringComparison.Ordinal));
        }
        finally
        {
            lab.NvramReadFails = false;
            await stop.CancelAsync();
            await running;
        }
    }

    private async Task<Guid> FirmwareJobAsync(HttpClient client, ConnectionDto vcenter, RepositoryDto repository, string vmId, string name) =>
        (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = $"vSphere {name}", ConnectionId = vcenter.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(vmId, name)], RetryCount = 0,
        }, Ct))).Id;

    /// <summary>The <c>.vmx</c> lines of the VM home's encryption and vTPM, as written.</summary>
    private static List<string> SecureLines(string vmx) =>
        [.. vmx.Split('\n').Where(l => l.StartsWith("encryption.", StringComparison.Ordinal) || l.StartsWith("vtpm.", StringComparison.Ordinal))];
}
