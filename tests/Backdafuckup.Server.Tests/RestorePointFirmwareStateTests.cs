using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Data;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The firmware state on the restore point details (spec 2026-12-14-1553, A): a short form from the catalog's description
/// of the VM, never the content; "not saved" for VMs without it, nothing for restore points of other objects.
/// </summary>
public sealed class RestorePointFirmwareStateTests
{
    [Fact]
    public void A_saved_firmware_state_shows_kind_size_encryption_vtpm_and_key_provider()
    {
        var summary = new VmFirmwareState { Kind = VmFirmwareKinds.VmwareNvram, Content = new byte[299_008], Encrypted = true, KeyProviderId = "native-provider", HasVtpm = true }.Summary();

        var dto = Point(new VmDescriptor { VmId = "vm-1", Name = "app01", Firmware = "efi", SecureBoot = true, FirmwareState = summary }).FirmwareStateDto();

        Assert.Equal(new RestorePointFirmwareStateDto(true, "vmware-nvram", 299_008, true, true, "native-provider"), dto);
    }

    [Fact]
    public void A_vm_without_a_firmware_state_shows_not_saved_with_the_vtpm_its_description_names()
    {
        Assert.Equal(new RestorePointFirmwareStateDto(false, null, 0, false, false, null), Point(new VmDescriptor { VmId = "vm-1", Name = "app01" }).FirmwareStateDto());
        Assert.Equal(new RestorePointFirmwareStateDto(false, null, 0, false, true, null), Point(new VmDescriptor { VmId = "vm-1", Name = "app01", HasVtpm = true }).FirmwareStateDto());
        Assert.Equal(
            new RestorePointFirmwareStateDto(false, null, 0, false, false, null),
            Point(new VmDescriptor { VmId = "pc-1", Name = "PC-07" }, RestorePointObjectKinds.Computer).FirmwareStateDto());
    }

    /// <summary>
    /// An XCP-ng VM's metadata carries its UEFI variables in every restore point, also in those from before the catalog
    /// named them: without a summary the details say nothing rather than "not saved". A computer's never holds them.
    /// </summary>
    [Fact]
    public void An_xcpng_vm_without_a_summary_shows_none_rather_than_not_saved()
    {
        Assert.Null(Point(new VmDescriptor { VmId = "vm-1", Name = "app01", HasVtpm = true }).FirmwareStateDto(metadataCarriesNvram: true));
        Assert.Equal(
            new RestorePointFirmwareStateDto(false, null, 0, false, false, null),
            Point(new VmDescriptor { VmId = "pc-1", Name = "PC-07" }, RestorePointObjectKinds.Computer).FirmwareStateDto(metadataCarriesNvram: true));
        var summary = new VmFirmwareState { Kind = VmFirmwareKinds.XenNvram, Content = new byte[4096] }.Summary();
        Assert.Equal(
            new RestorePointFirmwareStateDto(true, VmFirmwareKinds.XenNvram, 4096, false, false, null),
            Point(new VmDescriptor { VmId = "vm-1", Name = "app01", FirmwareState = summary }).FirmwareStateDto(metadataCarriesNvram: true));
    }

    [Fact]
    public void Restore_points_of_other_objects_and_without_a_description_show_none()
    {
        Assert.Null(Point(new VmDescriptor { VmId = "web", Name = "web" }, RestorePointObjectKinds.KubernetesNamespace).FirmwareStateDto());
        Assert.Null(Point(null).FirmwareStateDto());
    }

    /// <summary>The catalog keeps the VM's description as JSON: rows written before the firmware state read without one.</summary>
    [Fact]
    public void A_catalog_description_from_before_the_firmware_state_reads_without_one()
    {
        const string old = """{"VmId":"vm-1","Name":"app01","VCpus":2,"MemoryBytes":4294967296,"Firmware":"efi","SecureBoot":true,"HasVtpm":false,"Nics":[]}""";

        var vm = JsonSerializer.Deserialize<VmDescriptor>(old, JsonSerializerOptions.Default)!;

        Assert.Null(vm.FirmwareState);
        Assert.False(Point(vm).FirmwareStateDto()!.Saved);
        var summary = new VmFirmwareSummary(VmFirmwareKinds.HyperVVmgs, 4 << 20, false, true, null);
        var stored = JsonSerializer.Serialize(vm with { FirmwareState = summary }, JsonSerializerOptions.Default);
        Assert.Equal(summary, JsonSerializer.Deserialize<VmDescriptor>(stored, JsonSerializerOptions.Default)!.FirmwareState);
    }

    private static RestorePointEntity Point(VmDescriptor? vm, string kind = RestorePointObjectKinds.Vm) => new()
    {
        JobName = "daily",
        PlatformId = "vc",
        VmNativeId = vm?.VmId ?? "vm-1",
        VmName = vm?.Name ?? "app01",
        ObjectKind = kind,
        Vm = vm,
    };
}
