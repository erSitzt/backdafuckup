using System.Globalization;
using System.Text.Json.Nodes;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Xen;

/// <summary>
/// A physical computer as an XCP-ng VM (P2V): a clone of the pool's template for its Windows (its platform flags:
/// Viridian, the PV driver device id), sized from <see cref="MachineVmSpec"/>, with the restored VDIs (the boot disk first,
/// emulated IDE until the PV drivers are in), an empty CD drive for the guest tools, and NICs with generated MACs.
/// </summary>
internal static class XenMachineVm
{
    public const string FallbackTemplate = "Other install media";

    /// <summary>The pool templates that fit the OS, best first.</summary>
    public static IReadOnlyList<string> TemplateNames(MachineVmOs os)
    {
        ArgumentNullException.ThrowIfNull(os);
        if (!os.IsWindows)
        {
            return [];
        }

        var bits = string.Equals(os.Architecture, "x86", StringComparison.OrdinalIgnoreCase) ? "32-bit" : "64-bit";
        var build = os.Build;
        if (os.IsServer)
        {
            return build switch
            {
                >= 26100 => ["Windows Server 2025 (64-bit)", "Windows Server 2022 (64-bit)"],
                >= 20348 => ["Windows Server 2022 (64-bit)", "Windows Server 2019 (64-bit)"],
                >= 17763 => ["Windows Server 2019 (64-bit)", "Windows Server 2016 (64-bit)"],
                >= 14393 => ["Windows Server 2016 (64-bit)"],
                >= 9200 => ["Windows Server 2012 R2 (64-bit)", "Windows Server 2012 (64-bit)"],
                _ => ["Windows Server 2008 R2 (64-bit)"],
            };
        }

        return build switch
        {
            >= 22000 => ["Windows 11", "Windows 11 (64-bit)", "Windows 10 (64-bit)"],
            >= 10240 => [$"Windows 10 ({bits})"],
            >= 9200 => [$"Windows 8.1 ({bits})", $"Windows 8 ({bits})"],
            _ => [$"Windows 7 ({bits})"],
        };
    }

    /// <summary>What does not fit, or what the VM will lack.</summary>
    public static (List<string> Errors, List<string> Warnings) Check(MachineVmSpec machine, IReadOnlyDictionary<string, string> networkMap, IReadOnlyDictionary<string, JsonObject> vms,
        JsonObject? pool)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var errors = new List<string>();
        var warnings = new List<string>();
        foreach (var nic in machine.Nics.Where(n => !networkMap.ContainsKey(n.Key)))
        {
            errors.Add($"Choose a network for the computer's NIC {nic.Name} ({nic.Key}).");
        }

        foreach (var disk in machine.Disks.Where(d => d.CapacityBytes > 2040L << 30))
        {
            errors.Add($"Disk {disk.Name} has {disk.CapacityBytes / (1L << 30)} GiB; XCP-ng's VHD storage takes at most 2040 GiB per disk.");
        }

        if (machine.Disks.Count > 3)
        {
            warnings.Add($"The computer has {machine.Disks.Count} disks: Windows sees the first three (emulated IDE) until the XCP-ng guest tools (PV drivers) are installed.");
        }

        if (Template(machine.Os, vms) is null)
        {
            warnings.Add($"The pool has no template for {machine.Os.Name ?? "the computer's OS"}; the VM is made from '{FallbackTemplate}' (without Viridian, Windows runs slower).");
        }

        if (machine.SecureBoot && string.Equals(machine.Firmware, "efi", StringComparison.OrdinalIgnoreCase) && XenSecureBoot.PoolCertificates(pool) is null)
        {
            warnings.Add("The computer booted with Secure Boot, but the pool has no UEFI certificates (secureboot-certs install): the VM starts without Secure Boot.");
        }

        return (errors, warnings);
    }

    /// <summary>The reference and name of the pool's template for the OS; null when the pool has none of them.</summary>
    public static (string Ref, string Name)? Template(MachineVmOs os, IReadOnlyDictionary<string, JsonObject> vms)
    {
        var templates = vms.Where(v => v.Value.Bool("is_a_template") && !v.Value.Bool("is_a_snapshot") && v.Value.Map("other_config").GetValueOrDefault("default_template") == "true")
            .ToDictionary(v => v.Value.Str("name_label"), v => v.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var name in TemplateNames(os))
        {
            if (templates.TryGetValue(name, out var reference))
            {
                return (reference, name);
            }
        }

        return null;
    }

    /// <summary>Creates the halted VM with the restored disks (<paramref name="sourceToVdi"/>: disk id at the backup → VDI uuid) and its NICs.</summary>
    /// <param name="recorded">Called with the VM's reference and uuid right after it exists (the restore's ledger).</param>
    public static async Task<string> CreateAsync(
        XapiSession xapi, VmRestorePlan plan, MachineVmSpec machine, IReadOnlyDictionary<string, string> sourceToVdi, IOperationLog log, Func<string, string, Task> recorded,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(xapi);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(recorded);
        var vms = await xapi.GetAllRecordsAsync("VM", cancellationToken).ConfigureAwait(false);
        var template = Template(machine.Os, vms)
            ?? vms.Where(v => v.Value.Bool("is_a_template") && v.Value.Str("name_label") == FallbackTemplate).Select(v => ((string, string)?)(v.Key, FallbackTemplate)).FirstOrDefault()
            ?? throw new InvalidOperationException($"The pool has neither a template for {machine.Os.Name ?? "the computer's OS"} nor '{FallbackTemplate}'.");
        var templateRecord = vms[template.Ref];

        var vmRef = await xapi.CallStringAsync("VM.clone", cancellationToken, template.Ref, plan.VmName).ConfigureAwait(false);
        var vm = await xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        await recorded(vmRef, vm.Str("uuid")).ConfigureAwait(false);

        // A VM, not a template, and nothing VM.provision would make disks from.
        await xapi.CallAsync("VM.set_is_a_template", cancellationToken, vmRef, false).ConfigureAwait(false);
        foreach (var key in new[] { "disks", "default_template", "install-methods" })
        {
            await xapi.CallAsync("VM.remove_from_other_config", cancellationToken, vmRef, key).ConfigureAwait(false);
        }

        await xapi.CallAsync("VM.set_name_description", cancellationToken, vmRef,
            $"The computer {plan.Manifest.Vm.Name}, restored by backdafuckup from {plan.Manifest.CreatedUtc:yyyy-MM-dd HH:mm} UTC").ConfigureAwait(false);

        // CPUs in one socket (Windows client editions use at most two sockets); the maximum first when it grows.
        var cpus = Math.Max(1, machine.Cpus).ToString(CultureInfo.InvariantCulture);
        if (machine.Cpus > templateRecord.Long("VCPUs_max"))
        {
            await xapi.CallAsync("VM.set_VCPUs_max", cancellationToken, vmRef, cpus).ConfigureAwait(false);
            await xapi.CallAsync("VM.set_VCPUs_at_startup", cancellationToken, vmRef, cpus).ConfigureAwait(false);
        }
        else
        {
            await xapi.CallAsync("VM.set_VCPUs_at_startup", cancellationToken, vmRef, cpus).ConfigureAwait(false);
            await xapi.CallAsync("VM.set_VCPUs_max", cancellationToken, vmRef, cpus).ConfigureAwait(false);
        }

        await XenSecureBoot.SetPlatformAsync(xapi, vmRef, "cores-per-socket", cpus, cancellationToken).ConfigureAwait(false);
        var memory = Math.Max(machine.MemoryBytes, 1L << 30);
        var staticMin = Math.Min(templateRecord.Long("memory_static_min") is > 0 and var min ? min : memory, memory);
        var bytes = memory.ToString(CultureInfo.InvariantCulture);
        await xapi.CallAsync("VM.set_memory_limits", cancellationToken, vmRef, staticMin.ToString(CultureInfo.InvariantCulture), bytes, bytes, bytes).ConfigureAwait(false);

        var efi = string.Equals(machine.Firmware, "efi", StringComparison.OrdinalIgnoreCase);
        var boot = new JsonObject();
        foreach (var (key, value) in templateRecord.Map("HVM_boot_params"))
        {
            boot[key] = value;
        }

        boot["firmware"] = efi ? "uefi" : "bios";
        boot["order"] = "cd";
        await xapi.CallAsync("VM.set_HVM_boot_params", cancellationToken, vmRef, boot).ConfigureAwait(false);
        var pool = (await xapi.GetAllRecordsAsync("pool", cancellationToken).ConfigureAwait(false)).Values.FirstOrDefault();
        // The VM's UEFI variables start with the pool's certificates: a boot manager signed by the Windows UEFI CA 2023 needs
        // them to hold it (spec 2026-12-14-1553, E).
        var fallback = efi && machine.SecureBoot && XenSecureBoot.PoolCertificates(pool) is not null && XenSecureBoot.NeedsSecureBootOff(pool, plan.BootManager);
        var secureBoot = efi && machine.SecureBoot && XenSecureBoot.PoolCertificates(pool) is not null && !fallback;
        await XenSecureBoot.SetPlatformAsync(xapi, vmRef, "secureboot", secureBoot ? "true" : "false", cancellationToken).ConfigureAwait(false);

        // The boot disk at device 0; device 3 is the CD drive, as XCP-ng's own VMs have it.
        var device = 0;
        foreach (var disk in machine.Disks.OrderByDescending(d => d.Boot))
        {
            if (device == 3)
            {
                device++;
            }

            var vdiUuid = sourceToVdi.GetValueOrDefault(disk.SourceDiskId) ?? throw new InvalidOperationException($"Disk {disk.Name} of the computer was not restored.");
            var vdiRef = await xapi.TryGetByUuidAsync("VDI", vdiUuid, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"The restored VDI {vdiUuid} is gone.");
            await xapi.CallStringAsync("VBD.create", cancellationToken, Vbd(vmRef, vdiRef, device++, disk.Boot, "Disk")).ConfigureAwait(false);
        }

        await xapi.CallStringAsync("VBD.create", cancellationToken, Vbd(vmRef, "OpaqueRef:NULL", 3, false, "CD")).ConfigureAwait(false);

        var connect = plan.ConnectNics == true;
        foreach (var nic in machine.Nics)
        {
            var network = await xapi.TryGetByUuidAsync("network", plan.NetworkMap[nic.Key], cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Network {plan.NetworkMap[nic.Key]} does not exist.");
            await xapi.CallStringAsync("VIF.create", cancellationToken, new JsonObject
            {
                ["device"] = nic.Key,
                ["network"] = network,
                ["VM"] = vmRef,
                ["MAC"] = string.Empty,
                ["MTU"] = "1500",
                ["other_config"] = new JsonObject(),
                ["qos_algorithm_type"] = string.Empty,
                ["qos_algorithm_params"] = new JsonObject(),
                // No traffic until it is switched on: the computer may still be on the network with the same name and addresses.
                ["locking_mode"] = connect ? "network_default" : "disabled",
                ["ipv4_allowed"] = new JsonArray(),
                ["ipv6_allowed"] = new JsonArray(),
            }).ConfigureAwait(false);
        }

        log.Info($"Created VM '{plan.VmName}' ({vm.Str("uuid")}) from the template '{template.Name}' with the facts of the computer {plan.Manifest.Vm.Name}: {cpus} CPUs, " +
                 $"{memory / (1L << 20)} MiB memory, {(efi ? "UEFI" : "BIOS")}{(secureBoot ? " with Secure Boot" : string.Empty)}, {machine.Disks.Count} disk(s), an empty CD drive for the guest tools.");
        if (fallback)
        {
            log.Warning(SecureBootFallback.Warning(plan.VmName, plan.BootManager!, XenSecureBoot.PoolDefaults));
        }

        if (machine.Nics.Count > 0 && !connect)
        {
            log.Info($"The NICs of {plan.VmName} pass no traffic (locking mode 'disabled'): the computer may still be on the network. " +
                     "Set them to 'network default' in Xen Orchestra once that is sorted out.");
        }

        return vmRef;
    }

    private static JsonObject Vbd(string vmRef, string vdiRef, int device, bool bootable, string type) => new()
    {
        ["VM"] = vmRef,
        ["VDI"] = vdiRef,
        ["userdevice"] = device.ToString(CultureInfo.InvariantCulture),
        ["bootable"] = bootable,
        ["mode"] = type == "CD" ? "RO" : "RW",
        ["type"] = type,
        ["unpluggable"] = false,
        ["empty"] = type == "CD",
        ["other_config"] = new JsonObject(),
        ["qos_algorithm_type"] = string.Empty,
        ["qos_algorithm_params"] = new JsonObject(),
        ["device"] = string.Empty,
    };
}
