using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.HyperV.Tests;

/// <summary>A physical computer as a Hyper-V VM (P2V): the generation from its firmware, the boot disk where that generation boots.</summary>
public sealed class HyperVMachineConfigTests
{
    [Fact]
    public void A_uefi_computer_is_a_generation_2_vm_with_its_boot_disk_first_on_scsi_and_new_macs()
    {
        var config = HyperVMachineConfig.Create(Machine("efi", secureBoot: true, "linux"), "PC-07", "computer-1");

        Assert.Equal((2, true, HyperVMachineConfig.MicrosoftUefiCaTemplate, false), (config.Vm.Generation, config.Vm.SecureBoot, config.Vm.SecureBootTemplateId, config.Vm.DynamicMemory));
        Assert.Equal([("disk1", "SCSI", 0, 0), ("disk0", "SCSI", 0, 1), ("disk2", "SCSI", 0, 2)], config.Vm.Disks.Select(d => (d.Key, d.ControllerType, d.Controller, d.Location)));
        Assert.Equal([("Ethernet", string.Empty), ("Network Adapter 1", string.Empty)], config.Vm.Nics.Select(n => (n.Name, n.Mac)));
        Assert.Equal((4, 4L << 30), (config.Vm.ProcessorCount, config.Vm.MemoryBytes));
        Assert.Equal(string.Empty, config.Host);
    }

    [Fact]
    public void A_bios_computer_is_a_generation_1_vm_that_boots_from_ide_with_its_other_disks_on_scsi()
    {
        var config = HyperVMachineConfig.Create(Machine("bios", secureBoot: false, "windows") with { MemoryBytes = (3L << 30) + 1, Cpus = 100 }, "PC-08", "computer-2");

        Assert.Equal((1, false, (string?)null), (config.Vm.Generation, config.Vm.SecureBoot, config.Vm.SecureBootTemplateId));
        Assert.Equal([("disk1", "IDE", 0, 0), ("disk0", "SCSI", 0, 0), ("disk2", "SCSI", 0, 1)], config.Vm.Disks.Select(d => (d.Key, d.ControllerType, d.Controller, d.Location)));

        // Memory in whole 2 MiB; a generation 1 VM takes at most 64 CPUs.
        Assert.Equal(((3L << 30) + (2L << 20), 64), (config.Vm.MemoryBytes, config.Vm.ProcessorCount));
    }

    [Fact]
    public void A_controller_or_nic_chosen_for_vsphere_is_a_warning_on_hyperv()
    {
        var (none, nothing) = HyperVMachineConfig.Check(Machine("efi", secureBoot: true, "windows"));
        Assert.Empty(none);
        Assert.Empty(nothing);

        var (errors, warnings) = HyperVMachineConfig.Check(Machine("efi", secureBoot: true, "windows") with { Controller = MachineDiskControllers.Sata });
        Assert.Empty(errors);
        Assert.Contains("apply to vSphere", Assert.Single(warnings), StringComparison.Ordinal);
    }

    private static MachineVmSpec Machine(string firmware, bool secureBoot, string family) => new()
    {
        Firmware = firmware,
        SecureBoot = secureBoot,
        Cpus = 4,
        MemoryBytes = 4L << 30,
        Os = new MachineVmOs(family, "Test OS", "10.0.26100", 3, "x64"),
        Disks =
        [
            new MachineVmDisk("disk0", "gpt-0", "#0 data", 100L << 30, false),
            new MachineVmDisk("disk1", "gpt-1", "#1 system", 200L << 30, true),
            new MachineVmDisk("disk2", "gpt-2", "#2 data", 300L << 30, false),
        ],
        Nics = [new MachineVmNic("0", "Ethernet", "00:11:22:33:44:55"), new MachineVmNic("1", " ", null)],
    };
}
