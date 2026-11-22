using System.Globalization;
using System.Xml.Linq;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.VSphere.Vim;

namespace Backdafuckup.VSphere;

/// <summary>
/// A physical computer as a vSphere VM (P2V): a <see cref="VSphereConfig"/> built from <see cref="MachineVmSpec"/>, with
/// devices as vCenter would describe them (a disk controller Windows has a driver for, one disk per backed-up disk whose
/// backing UUID is the disk's id at the backup, NICs with generated MACs), so restores create it like any backed-up VM.
/// </summary>
internal static class VSphereMachineConfig
{
    private const int FirstControllerKey = 1000;
    private const int FirstDiskKey = 2000;
    private const int FirstNicKey = 4000;

    /// <summary>The device key of the NIC with the machine key <paramref name="nicKey"/> ("0", "1", …).</summary>
    public static string NicDeviceKey(string nicKey) =>
        (FirstNicKey + int.Parse(nicKey, NumberStyles.None, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture);

    /// <summary>The controller type for the choice ("auto": LSI Logic SAS, which every Windows since Vista has a driver for).</summary>
    public static string ControllerType(string controller) => controller switch
    {
        MachineDiskControllers.Sata => "VirtualAHCIController",
        MachineDiskControllers.Pvscsi => "ParaVirtualSCSIController",
        MachineDiskControllers.Ide => "VirtualIDEController",
        _ => "VirtualLsiLogicSASController",
    };

    /// <summary>The NIC type for the choice ("auto": E1000E, which Windows 8 / Server 2012 and later have a driver for).</summary>
    public static string NicType(string model, MachineVmOs os) => model switch
    {
        MachineNicModels.Vmxnet3 => "VirtualVmxnet3",
        MachineNicModels.E1000 => "VirtualE1000",
        MachineNicModels.E1000e => "VirtualE1000e",
        _ => os.IsWindows && os.Build is > 0 and < 9200 ? "VirtualE1000" : "VirtualE1000e",
    };

    /// <summary>Disks per controller and the units they get (SCSI skips unit 7, the controller's own).</summary>
    public static IReadOnlyList<int> Units(string controllerType) => controllerType switch
    {
        "VirtualAHCIController" => [.. Enumerable.Range(0, 30)],
        "VirtualIDEController" => [0, 1],
        _ => [.. Enumerable.Range(0, 16).Where(u => u != 7)],
    };

    /// <summary>The guest OS id vSphere 7 and 8 both know (Windows 11 runs as "Windows 10 or later").</summary>
    public static string GuestId(MachineVmOs os)
    {
        if (!os.IsWindows)
        {
            return "otherGuest64";
        }

        var x86 = string.Equals(os.Architecture, "x86", StringComparison.OrdinalIgnoreCase);
        var build = os.Build;
        if (os.IsServer)
        {
            return build switch
            {
                >= 20348 => "windows2019srvNext_64Guest",
                >= 17763 => "windows2019srv_64Guest",
                >= 14393 => "windows9Server64Guest",
                >= 9200 => "windows8Server64Guest",
                _ => "windows7Server64Guest",
            };
        }

        return build switch
        {
            >= 10240 => x86 ? "windows9Guest" : "windows9_64Guest",
            >= 9200 => x86 ? "windows8Guest" : "windows8_64Guest",
            _ => x86 ? "windows7Guest" : "windows7_64Guest",
        };
    }

    public static VSphereConfig Create(MachineVmSpec machine, string computerName, string computerId)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var devices = new List<XElement>();
        var controllerType = ControllerType(machine.Controller);
        var units = Units(controllerType);
        var ide = controllerType == "VirtualIDEController";

        // The boot disk first: firmware boots from the first disk of the first controller.
        var disks = machine.Disks.OrderByDescending(d => d.Boot).ToList();
        var controllers = (disks.Count + units.Count - 1) / units.Count;
        for (var c = 0; c < controllers && !ide; c++)
        {
            devices.Add(VimXml.Typed(
                "VirtualDevice", controllerType,
                VimXml.E("key", FirstControllerKey + c),
                VimXml.E("deviceInfo", VimXml.E("label", $"{Label(controllerType)} {c}"), VimXml.E("summary", Label(controllerType))),
                VimXml.E("busNumber", c),
                controllerType is "VirtualAHCIController" ? null : VimXml.E("sharedBus", "noSharing")));
        }

        for (var i = 0; i < disks.Count; i++)
        {
            var disk = disks[i];
            // IDE: the VM's own two controllers (keys 200 and 201), which every new VM has.
            var controllerKey = ide ? 200 + i / units.Count : FirstControllerKey + i / units.Count;
            devices.Add(VimXml.Typed(
                "VirtualDevice", "VirtualDisk",
                VimXml.E("key", FirstDiskKey + i),
                VimXml.E("deviceInfo", VimXml.E("label", $"Hard disk {i + 1}"), VimXml.E("summary", disk.Name)),
                VimXml.Typed("backing", "VirtualDiskFlatVer2BackingInfo", VimXml.E("fileName", string.Empty), VimXml.E("diskMode", "persistent"), VimXml.E("uuid", disk.SourceDiskId)),
                VimXml.E("controllerKey", controllerKey),
                VimXml.E("unitNumber", units[i % units.Count]),
                VimXml.E("capacityInKB", (disk.CapacityBytes + 1023) / 1024),
                VimXml.E("capacityInBytes", disk.CapacityBytes)));
        }

        var nicType = NicType(machine.NicModel, machine.Os);
        foreach (var nic in machine.Nics)
        {
            // No MAC: vCenter only accepts its own range as a manual one, and the computer may still be on the network.
            devices.Add(VimXml.Typed(
                "VirtualDevice", nicType,
                VimXml.E("key", int.Parse(NicDeviceKey(nic.Key), CultureInfo.InvariantCulture)),
                VimXml.E("deviceInfo", VimXml.E("label", $"Network adapter {int.Parse(nic.Key, CultureInfo.InvariantCulture) + 1}"), VimXml.E("summary", nic.Name)),
                VimXml.E("connectable", VimXml.E("startConnected", "true"), VimXml.E("allowGuestControl", "true"), VimXml.E("connected", "false")),
                VimXml.E("addressType", "generated")));
        }

        var efi = string.Equals(machine.Firmware, "efi", StringComparison.OrdinalIgnoreCase);
        return new VSphereConfig(
            computerName,
            computerId,
            BiosUuid: null,
            GuestId: GuestId(machine.Os),
            GuestFullName: machine.Os.Name,
            HardwareVersion: null,
            Firmware: efi ? "efi" : "bios",
            // One socket: Windows client editions use at most two.
            NumCpu: Math.Max(1, machine.Cpus),
            CoresPerSocket: Math.Max(1, machine.Cpus),
            MemoryMb: Math.Max(4, (machine.MemoryBytes / (1024 * 1024) + 3) / 4 * 4),
            Annotation: $"Restored from the computer {computerName}.",
            DevicesXml: VimXml.E("devices", devices).ToString(SaveOptions.DisableFormatting),
            EfiSecureBoot: efi && machine.SecureBoot ? true : null);
    }

    /// <summary>What does not fit or what the restored Windows has no driver for.</summary>
    public static (List<string> Errors, List<string> Warnings) Check(MachineVmSpec machine, IReadOnlyDictionary<string, string> networkMap)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var errors = new List<string>();
        var warnings = new List<string>();
        var controllerType = ControllerType(machine.Controller);
        if (controllerType == "VirtualIDEController" && machine.Disks.Count > 4)
        {
            errors.Add($"The computer has {machine.Disks.Count} disks; IDE takes at most 4. Choose LSI Logic SAS or SATA.");
        }
        else if (machine.Disks.Count > 4 * Units(controllerType).Count)
        {
            errors.Add($"The computer has {machine.Disks.Count} disks, more than 4 {Label(controllerType)} controllers take.");
        }

        if (controllerType == "ParaVirtualSCSIController" && machine.Os.IsWindows)
        {
            warnings.Add("Windows has no inbox driver for VMware Paravirtual SCSI: the VM only boots when VMware Tools were installed on the computer.");
        }

        if (machine.NicModel == MachineNicModels.Vmxnet3 && machine.Os.IsWindows)
        {
            warnings.Add("Windows has no inbox driver for VMXNET3: the network works once VMware Tools are installed in the VM.");
        }

        foreach (var nic in machine.Nics.Where(n => !networkMap.ContainsKey(n.Key)))
        {
            errors.Add($"Choose a network for the computer's NIC {nic.Name} ({nic.Key}).");
        }

        return (errors, warnings);
    }

    private static string Label(string controllerType) => controllerType switch
    {
        "VirtualAHCIController" => "SATA controller",
        "ParaVirtualSCSIController" => "VMware Paravirtual SCSI controller",
        "VirtualIDEController" => "IDE controller",
        _ => "LSI Logic SAS controller",
    };
}
