using System.Text.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.HyperV.Tests;

/// <summary>
/// The VM configuration a Hyper-V restore point stores (<see cref="HyperVArtifactKinds.MetadataFormat"/>): the guest state
/// file is an optional member (spec 2026-12-14-1553, A), and configurations from before it still read.
/// </summary>
public sealed class HyperVVmConfigTests
{
    [Fact]
    public void A_configuration_from_before_the_firmware_state_reads_without_one()
    {
        // What versions before the firmware state wrote: the same members without it.
        var json = JsonSerializer.SerializeToNode(new HyperVVmConfig(Vm(), "hv01", "hvc"))!.AsObject();
        Assert.True(json.Remove(nameof(HyperVVmConfig.FirmwareState)));

        var config = JsonSerializer.Deserialize<HyperVVmConfig>(json.ToJsonString())!;

        Assert.Null(config.FirmwareState);
        Assert.Equal(("hv01", "hvc", "app01", true), (config.Host, config.Cluster, config.Vm.Name, config.Vm.SecureBoot));
        Assert.Equal(["scsi0:0"], config.Vm.Disks.Select(d => d.Key));
    }

    [Fact]
    public void The_guest_state_file_survives_the_round_trip_byte_for_byte()
    {
        var vmgs = new byte[1 << 20];
        new Random(6).NextBytes(vmgs);
        var config = new HyperVVmConfig(Vm(), "hv01", null, new VmFirmwareState { Kind = VmFirmwareKinds.HyperVVmgs, Content = vmgs, HasVtpm = true });

        var read = JsonSerializer.Deserialize<HyperVVmConfig>(JsonSerializer.SerializeToUtf8Bytes(config))!;

        var firmware = read.FirmwareState!;
        Assert.Equal(vmgs, firmware.Content);
        Assert.Equal((VmFirmwareKinds.HyperVVmgs, false, null, null, true), (firmware.Kind, firmware.Encrypted, firmware.KeyProviderId, firmware.KeyId, firmware.HasVtpm));
        Assert.Null(firmware.VmxLines);
        Assert.Equal(new VmFirmwareSummary(VmFirmwareKinds.HyperVVmgs, 1 << 20, false, true, null), firmware.Summary());
    }

    [Fact]
    public void The_checkpoints_configuration_and_runtime_state_travel_with_the_guest_state_under_their_names()
    {
        var vmgs = new byte[4096];
        new Random(7).NextBytes(vmgs);
        var vmcx = "{\"configuration\":1}"u8.ToArray();
        var vmrs = new byte[] { 1, 2, 3 };
        const string id = "6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21";
        var state = new VmFirmwareState
        {
            Kind = VmFirmwareKinds.HyperVVmgs, Content = vmgs, ContentName = $"{id}.vmgs", HasVtpm = true,
            Files = new Dictionary<string, byte[]> { [$"{id}.vmcx"] = vmcx, [$"{id}.vmrs"] = vmrs },
        };

        var read = JsonSerializer.Deserialize<HyperVVmConfig>(JsonSerializer.SerializeToUtf8Bytes(new HyperVVmConfig(Vm(), "hv01", null, state)))!.FirmwareState!;

        Assert.Equal(vmgs, read.Content);
        Assert.Equal($"{id}.vmgs", read.ContentName);
        Assert.Equal([$"{id}.vmcx", $"{id}.vmrs"], read.Files!.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(vmcx, read.Files[$"{id}.vmcx"]);
        Assert.Equal(vmrs, read.Files[$"{id}.vmrs"]);
        // The summary counts the guest state file only: the companions are a few KB.
        Assert.Equal(4096, read.Summary().SizeBytes);
        // The logged form names the files, not their bytes.
        Assert.Contains($"Files = [{id}.vmcx (19 bytes), {id}.vmrs (3 bytes)]", state.ToString(), StringComparison.Ordinal);

        // Everything an import needs, by name; without the configuration there is nothing to import.
        Assert.Equal([$"{id}.vmcx", $"{id}.vmgs", $"{id}.vmrs"], HyperVGuestStateTransfer.ImportFiles(read)!.Keys.Order(StringComparer.Ordinal));
        Assert.Null(HyperVGuestStateTransfer.ImportFiles(read with { Files = new Dictionary<string, byte[]> { [$"{id}.vmrs"] = vmrs } }));
        Assert.Null(HyperVGuestStateTransfer.ImportFiles(read with { Files = null }));
    }

    private static HyperVVm Vm() => new(
        "0f0e0d0c-0b0a-4909-8807-060504030201", "app01", "running", 2, "12.0", 2, 4L << 30, false, true, "1734c6e8-3154-4dda-ba5f-a874cc483422", null,
        @"C:\ClusterStorage\Volume1\app01", true, "hv01", true,
        [new HyperVDisk("scsi0:0", "SCSI", 0, 0, "vhdx", @"C:\ClusterStorage\Volume1\app01\app01.vhdx", 40L << 30, "disk-1")],
        [new HyperVNic("Network Adapter", "00155D010203", "LAN", null)], null);
}
