using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.HyperV;

/// <summary>
/// A physical computer as a Hyper-V VM (P2V): a <see cref="HyperVVmConfig"/> built from <see cref="MachineVmSpec"/>. A UEFI
/// computer becomes a generation 2 VM with its disks on the synthetic SCSI controller, the boot disk first (the firmware
/// boots the first disk); a BIOS computer a generation 1 VM that boots from IDE 0:0, its other disks on SCSI. Windows has
/// the drivers of both controllers (storvsc, intelide) and of the synthetic network adapter (netvsc) inbox.
/// </summary>
public static class HyperVMachineConfig
{
    /// <summary>Hyper-V's Secure Boot template for Windows.</summary>
    public const string MicrosoftWindowsTemplate = "1734c6e8-3154-4dda-ba5f-a874cc483422";

    /// <summary>Hyper-V's Secure Boot template for systems signed by the Microsoft UEFI CA (Linux distributions).</summary>
    public const string MicrosoftUefiCaTemplate = "272e7447-90a4-4563-a4b9-8e4ab00526ce";

    /// <summary>Locations of one SCSI controller.</summary>
    private const int ScsiLocations = 64;

    public static HyperVVmConfig Create(MachineVmSpec machine, string computerName, string computerId)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var efi = string.Equals(machine.Firmware, "efi", StringComparison.OrdinalIgnoreCase);
        var disks = new List<HyperVDisk>();
        var scsi = 0;
        foreach (var (disk, index) in machine.Disks.OrderByDescending(d => d.Boot).Select((d, i) => (d, i)))
        {
            disks.Add(!efi && index == 0
                ? new HyperVDisk(disk.Key, "IDE", 0, 0, "vhdx", null, disk.CapacityBytes, disk.SourceDiskId)
                : new HyperVDisk(disk.Key, "SCSI", scsi / ScsiLocations, scsi++ % ScsiLocations, "vhdx", null, disk.CapacityBytes, disk.SourceDiskId));
        }

        // New MAC addresses: the computer may still be on the network.
        var nics = machine.Nics.Select(n => new HyperVNic(string.IsNullOrWhiteSpace(n.Name) ? $"Network Adapter {n.Key}" : n.Name, string.Empty, null, null)).ToList();
        var vm = new HyperVVm(
            computerId, computerName, "off", efi ? 2 : 1, string.Empty,
            Math.Clamp(machine.Cpus, 1, efi ? 240 : 64),
            // Hyper-V takes memory in whole 2 MiB.
            Math.Max(512L << 20, (machine.MemoryBytes + (2L << 20) - 1) / (2L << 20) * (2L << 20)),
            DynamicMemory: false,
            SecureBoot: efi && machine.SecureBoot,
            SecureBootTemplateId: efi && machine.SecureBoot ? machine.Os.IsWindows ? MicrosoftWindowsTemplate : MicrosoftUefiCaTemplate : null,
            BiosGuid: null, ConfigurationPath: string.Empty, Clustered: false, OwnerNode: null, VssIntegration: false,
            disks, nics, $"Restored from the computer {computerName}.");
        return new HyperVVmConfig(vm, string.Empty, null);
    }

    /// <summary>What does not fit, or a choice that applies to another platform.</summary>
    public static (List<string> Errors, List<string> Warnings) Check(MachineVmSpec machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var errors = new List<string>();
        var warnings = new List<string>();
        if (machine.Disks.Count > 4 * ScsiLocations)
        {
            errors.Add($"The computer has {machine.Disks.Count} disks, more than the 4 SCSI controllers of a Hyper-V VM take.");
        }

        if (machine.Controller != MachineDiskControllers.Auto || machine.NicModel != MachineNicModels.Auto)
        {
            warnings.Add("The disk controller and network adapter chosen apply to vSphere: on Hyper-V the VM gets the synthetic SCSI controller " +
                         "(generation 2, or IDE for the boot disk of a BIOS computer) and the synthetic network adapter, which Windows has drivers for.");
        }

        return (errors, warnings);
    }
}
