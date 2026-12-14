using System.Text.Json;
using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.VSphere.Tests;

/// <summary>
/// The VM configuration a vSphere restore point stores (<see cref="VSphereArtifactKinds.MetadataFormat"/>): the firmware
/// state is an optional member (spec 2026-12-14-1553, A), and configurations from before it still read.
/// </summary>
public sealed class VSphereConfigTests
{
    /// <summary>A configuration as versions before the firmware state wrote it.</summary>
    private const string OldConfig = """
        {"Name":"web01","InstanceUuid":"50a1b2c3-0000-4000-8000-000000000001","BiosUuid":"42a1b2c3-0000-4000-8000-000000000001",
         "GuestId":"windows2019srvNext_64Guest","GuestFullName":"Microsoft Windows Server 2022 (64-bit)","HardwareVersion":"vmx-19",
         "Firmware":"efi","NumCpu":2,"CoresPerSocket":1,"MemoryMb":4096,"Annotation":null,"DevicesXml":"<ArrayOfVirtualDevice/>",
         "FolderId":"group-v3","ResourcePoolId":"resgroup-8","EfiSecureBoot":true}
        """;

    [Fact]
    public void A_configuration_from_before_the_firmware_state_reads_without_one()
    {
        var config = JsonSerializer.Deserialize<VSphereConfig>(OldConfig)!;

        Assert.Null(config.FirmwareState);
        Assert.Equal(("web01", "efi", true, "group-v3", "resgroup-8"), (config.Name, config.Firmware, config.EfiSecureBoot, config.FolderId, config.ResourcePoolId));
        Assert.Equal((2, 1, 4096L), (config.NumCpu, config.CoresPerSocket, config.MemoryMb));
    }

    [Fact]
    public void The_firmware_state_of_an_encrypted_vm_home_survives_the_round_trip_byte_for_byte()
    {
        var nvram = new byte[300 * 1024];
        new Random(14).NextBytes(nvram);
        "ENCOBJBE"u8.CopyTo(nvram);
        var state = new VmFirmwareState
        {
            Kind = VmFirmwareKinds.VmwareNvram,
            Content = nvram,
            Encrypted = true,
            KeyProviderId = "native-provider",
            KeyId = "",
            VmxLines =
            [
                new("encryption.keySafe", "vmware:key/list/(pair/(fqid/<VMWARE-NULL>/native-provider/1,HMAC-SHA-256,data))"),
                new("encryption.data", "AAAAAQAAAA"),
                new("vtpm.present", "TRUE"),
                new("vtpm.ekCSR", "MIICijCCAXICAQAwADANBg"),
                new("vtpm.ekCRT", "MIIDnzCCAoegAwIBAgIUQ"),
            ],
            HasVtpm = true,
        };
        var config = JsonSerializer.Deserialize<VSphereConfig>(OldConfig)! with { FirmwareState = state };

        var read = JsonSerializer.Deserialize<VSphereConfig>(JsonSerializer.SerializeToUtf8Bytes(config))!;

        var firmware = read.FirmwareState!;
        Assert.Equal(nvram, firmware.Content);
        Assert.Equal(
            (VmFirmwareKinds.VmwareNvram, true, "native-provider", "", true),
            (firmware.Kind, firmware.Encrypted, firmware.KeyProviderId, firmware.KeyId, firmware.HasVtpm));
        Assert.Equal(state.VmxLines, firmware.VmxLines);
        Assert.Equal(new VmFirmwareSummary(VmFirmwareKinds.VmwareNvram, 300 * 1024, true, true, "native-provider"), firmware.Summary());
        Assert.Equal(config.DevicesXml, read.DevicesXml);
    }

    [Fact]
    public void The_firmware_state_as_text_names_kind_size_and_flags_but_neither_content_nor_key()
    {
        var state = new VmFirmwareState
        {
            Kind = VmFirmwareKinds.VmwareNvram,
            Content = [1, 2, 3],
            Encrypted = true,
            KeyProviderId = "kms-1",
            KeyId = "key-7",
            VmxLines = [new("encryption.keySafe", "wrapped-key"), new("encryption.data", "encrypted-data")],
        };

        var text = state.ToString();

        Assert.Contains("vmware-nvram", text, StringComparison.Ordinal);
        Assert.Contains("SizeBytes = 3", text, StringComparison.Ordinal);
        Assert.Contains("kms-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("wrapped-key", text, StringComparison.Ordinal);
        Assert.DoesNotContain("encrypted-data", text, StringComparison.Ordinal);
        Assert.DoesNotContain("key-7", text, StringComparison.Ordinal);
    }
}
