using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Testing;
using Backdafuckup.Testing.Xapi;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Server.Tests;

/// <summary>The Secure Boot fallback on XCP-ng (spec 2026-12-14-1553, E).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task An_xcpng_vm_without_uefi_variables_comes_back_with_secure_boot_off_when_its_boot_manager_needs_the_2023_ca_the_pool_lacks()
    {
        var client = await SignedInClientAsync();
        var image = TestBootManagers.EfiDisk(64L << 20, ("EFI/Microsoft/Boot/bootmgfw.efi", TestBootManagers.Signed(BootManagerSigner.WindowsUefiCa2023)));
        _pool.SetUefiCertificates(FakeXenPool.UefiCertificates(BootManagerSigner.WindowsProductionPca2011));
        var point = await BackUpImageAsync(client, "sb01", image,
            beforeBackup: uuid =>
            {
                _pool.SetVmFirmware(uuid, secureBoot: true, efiVariables: null);
                return Task.CompletedTask;
            },
            configureJob: job => job with { GuestProcessing = false });

        // The pool's db lacks the 2023 CA: Secure Boot off, with the warning.
        var copy = await RestoreAsync("sb01-copy", "Warning");
        Assert.Equal("false", XapiRecord.Map(_pool.VmByName("sb01-copy").Vm, "platform")["secureboot"]);
        Assert.Contains(copy, l => l.Contains(@"The UEFI boot manager of the restore point, \EFI\Microsoft\Boot\bootmgfw.efi on disk ", StringComparison.Ordinal) &&
                                   l.Contains("is signed by Windows UEFI CA 2023.", StringComparison.Ordinal));
        Assert.Contains(copy, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains(
            @"sb01-copy gets Secure Boot off: its boot manager \EFI\Microsoft\Boot\bootmgfw.efi (disk ", StringComparison.Ordinal) && l.Contains(
            "is signed by the Windows UEFI CA 2023, which the pool's UEFI certificates (secureboot-certs install) lack.", StringComparison.Ordinal));

        // With the 2023 CA in the pool's db, Secure Boot stays on.
        _pool.SetUefiCertificates(FakeXenPool.UefiCertificates(BootManagerSigner.WindowsProductionPca2011, BootManagerSigner.WindowsUefiCa2023));
        var second = await RestoreAsync("sb01-second", "Succeeded");
        Assert.Equal("true", XapiRecord.Map(_pool.VmByName("sb01-second").Vm, "platform")["secureboot"]);
        Assert.DoesNotContain(second, l => l.Contains("gets Secure Boot off", StringComparison.Ordinal));

        async Task<List<string>> RestoreAsync(string name, string expected) =>
            (await RestoreVsphereAsync(client, new RestoreRequestDto { RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = name }, expected)).Log;
    }
}
