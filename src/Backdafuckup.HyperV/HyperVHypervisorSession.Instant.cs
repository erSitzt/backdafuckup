using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.HyperV;

/// <summary>
/// Instant recovery on Hyper-V (spec 2026-12-13-2014, Task 8): the host agent presents the restore point's disks, which the
/// server serves on tunnels, through its loopback iSCSI target; the VM runs from them as pass-through disks, its writes in
/// an overlay on the chosen storage; the move copies the disks into VHDX files while it runs and swaps them in after a
/// clean shutdown. Hosts are named by their computer name, storages by their id (<see cref="HyperVStorage"/>).
/// </summary>
public interface IHyperVInstantPlatform
{
    /// <summary>The connection's name for messages ("Hyper-V cluster bdfu-hvc").</summary>
    string ManagerName { get; }

    /// <summary>
    /// The host's agent and the storage's folder (none without <paramref name="storageId"/>); throws with what is wrong (host
    /// unknown or without agent, storage not reachable from it).
    /// </summary>
    HyperVInstantHost Resolve(string hostName, string? storageId);

    /// <summary>The VM to build from the restore point (its own configuration, or one from a computer's facts), its disks, and what keeps it from running here.</summary>
    HyperVInstantPlan PlanVm(
        RestorePointManifest manifest, VmMetadataBlob metadata, MachineVmSpec? machine, HyperVInstantHost host, IReadOnlyDictionary<string, string>? networkMap,
        bool leaveOutDisksNotBackedUp);

    /// <summary>A tunnel the host's agent opens for a disk the server serves.</summary>
    HyperVTunnel ExpectTunnel(HyperVInstantHost host);

    /// <summary>A new folder below the storage's folder (its name, or with _1, _2, … when that exists).</summary>
    Task<string> MakeFolderAsync(HyperVInstantHost host, string parent, string name, CancellationToken cancellationToken);

    /// <summary>Runs an instant-* operation on the host's agent; its answer.</summary>
    Task<HyperVInstant> InstantAsync(HyperVInstantHost host, HyperVCommand command, CancellationToken cancellationToken, TimeSpan? timeout = null);

    /// <summary>
    /// Creates the VM around the presented disks (their numbers by disk key) in <paramref name="folder"/>; not a cluster role
    /// (its disks are this host's). Before its first start it gets the backed-up UEFI variables, if the restore point has
    /// them (a vTPM comes back new and empty); <paramref name="log"/> says what came back.
    /// </summary>
    Task<(string VmId, IReadOnlyList<string> Warnings)> CreateVmAsync(
        HyperVInstantHost host, HyperVInstantPlan plan, string name, string folder, IReadOnlyDictionary<string, int> diskNumbers, bool connectNics, IOperationLog log,
        CancellationToken cancellationToken);

    Task SetStateAsync(HyperVInstantHost host, string vmId, string state, CancellationToken cancellationToken);

    /// <summary>The VM on the host, or null when it is gone.</summary>
    Task<HyperVVm?> GetVmAsync(HyperVInstantHost host, string vmId, CancellationToken cancellationToken);
}

/// <summary>The host of an instant recovery and the storage for its files.</summary>
/// <param name="Shared">The storage is a cluster shared volume: a VM moved there becomes a role of the cluster.</param>
public sealed record HyperVInstantHost(HyperVHostAgent Agent, string StorageId, string Root, bool Shared, string? Cluster);

/// <summary>A VM of an instant recovery: its configuration and its disks, in the order of the presentation.</summary>
/// <param name="Nics">The VM's NICs with the switches they get (new MAC addresses: the original may still run).</param>
public sealed record HyperVInstantPlan(
    HyperVVmConfig? Config, IReadOnlyList<HyperVInstantPlanDisk> Disks, IReadOnlyList<HyperVNicDefinition> Nics, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)
{
    /// <summary>The VM is built from a computer's facts (P2V), not from a VM's own configuration: it has no guest state to restore.</summary>
    public bool FromComputer { get; init; }

    /// <summary>The restore point's UEFI boot manager, for the Secure Boot fallback (spec 2026-12-14-1553, E); null: not looked at.</summary>
    public RestoreBootManager? BootManager { get; init; }
}

/// <param name="Empty">Left out of the backup: it starts empty (zeros).</param>
public sealed record HyperVInstantPlanDisk(string Key, string Name, long CapacityBytes, int SectorSize, bool Empty);

public sealed partial class HyperVHypervisorSession
{
    public string ManagerName
    {
        get
        {
            try
            {
                return Topology().Cluster is { } cluster ? $"Hyper-V cluster {cluster.Name}" : $"Hyper-V host {Address}";
            }
            catch (InvalidOperationException)
            {
                return $"Hyper-V {Address}";
            }
        }
    }

    public HyperVInstantHost Resolve(string hostName, string? storageId)
    {
        // Only this host's agent is needed: another node's may be away meanwhile (restarting after an update).
        var topology = HyperVTopology.Resolve(Hosts, Address).Answering();
        var agent = topology.Agents.FirstOrDefault(a => string.Equals(a.Host.ComputerName, hostName, StringComparison.OrdinalIgnoreCase))
            ?? throw new HyperVHostAgentMissingException($"{hostName} is not a host of {Address} with a connected host agent (connected: {string.Join(", ", topology.Agents.Select(a => a.Host.ComputerName))}).");
        if (string.IsNullOrEmpty(storageId))
        {
            return new HyperVInstantHost(agent, string.Empty, string.Empty, false, topology.Cluster?.Name);
        }
        var (owner, root) = HyperVStorage.Parse(storageId);
        if (owner is null)
        {
            var volume = topology.Cluster?.SharedVolumes.FirstOrDefault(v => string.Equals(v.Path, root, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"{root} is not a cluster shared volume of {Address}.");
            return new HyperVInstantHost(agent, storageId, volume.Path, true, topology.Cluster!.Name);
        }

        if (!string.Equals(owner, agent.Host.ComputerName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{root} is a volume of {owner}, but the VMs run on {agent.Host.ComputerName}: choose a volume of {agent.Host.ComputerName} or a cluster shared volume.");
        }

        var own = (agent.Host.Volumes ?? []).FirstOrDefault(v => string.Equals(v.Path, root, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"{agent.Host.ComputerName} has no volume {root}.");
        return new HyperVInstantHost(agent, storageId, own.Path, false, topology.Cluster?.Name);
    }

    public HyperVInstantPlan PlanVm(
        RestorePointManifest manifest, VmMetadataBlob metadata, MachineVmSpec? machine, HyperVInstantHost host, IReadOnlyDictionary<string, string>? networkMap,
        bool leaveOutDisksNotBackedUp)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(host);
        var problems = new List<string>();
        var warnings = new List<string>();
        HyperVVmConfig? config = null;
        if (machine is not null)
        {
            var (machineErrors, machineWarnings) = HyperVMachineConfig.Check(machine);
            problems.AddRange(machineErrors);
            warnings.AddRange(machineWarnings);
            config = HyperVMachineConfig.Create(machine, manifest.Vm.Name, manifest.Source.VmId);
        }
        else if (metadata.Format == HyperVArtifactKinds.MetadataFormat)
        {
            config = JsonSerializer.Deserialize<HyperVVmConfig>(metadata.Content);
        }
        else
        {
            problems.Add($"The restore point of {manifest.Vm.Name} holds a VM configuration in format {metadata.Format}, not a Hyper-V one: it runs on the platform it comes from.");
        }

        var disks = new List<HyperVInstantPlanDisk>();
        var nics = new List<HyperVNicDefinition>();
        if (config is not null)
        {
            foreach (var disk in manifest.Disks)
            {
                disks.Add(new HyperVInstantPlanDisk(disk.Key, disk.Name, disk.CapacityBytes, SectorSize(config, disk.Key), false));
            }

            foreach (var disk in leaveOutDisksNotBackedUp ? [] : manifest.ExcludedDisks)
            {
                disks.Add(new HyperVInstantPlanDisk(disk.Key, disk.Name, disk.CapacityBytes, SectorSize(config, disk.Key), true));
            }

            foreach (var disk in config.Vm.Disks.Where(d => d.Kind == "passthrough"))
            {
                warnings.Add($"The pass-through disk {disk.Key} of {config.Vm.Name} was not backed up; the VM runs without it.");
            }

            if (disks.Count == 0)
            {
                problems.Add($"The restore point of {manifest.Vm.Name} has no disks to run the VM from.");
            }

            var switches = host.Agent.Host.Switches ?? [];
            var map = networkMap ?? new Dictionary<string, string>();
            foreach (var network in map.Values.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!switches.Contains(network, StringComparer.OrdinalIgnoreCase))
                {
                    problems.Add($"Host {host.Agent.Host.ComputerName} has no virtual switch '{network}' (it has {(switches.Count == 0 ? "none" : string.Join(", ", switches))}).");
                }
            }

            // A NIC keeps its switch unless mapped (a computer's NICs are keyed "0", "1", …); an empty mapping leaves it without one.
            for (var i = 0; i < config.Vm.Nics.Count; i++)
            {
                var nic = config.Vm.Nics[i];
                var device = machine is not null ? machine.Nics[i].Key : NicDevice(config.Vm.Nics, i);
                var switchName = map.TryGetValue(device, out var mapped) ? mapped : nic.SwitchName;
                nics.Add(new HyperVNicDefinition(nic.Name, null, string.IsNullOrEmpty(switchName) ? null : switchName, nic.VlanId, machine is null ? nic.DeviceId : null));
            }
        }

        return new HyperVInstantPlan(config, disks, nics, problems, warnings) { FromComputer = machine is not null };

        static int SectorSize(HyperVVmConfig config, string key) =>
            config.Vm.Disks.FirstOrDefault(d => d.Key == key)?.LogicalSectorSize is 4096 ? 4096 : 512;
    }

    public HyperVTunnel ExpectTunnel(HyperVInstantHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return Hosts.ExpectTunnel(host.Agent.ProxyId);
    }

    public async Task<string> MakeFolderAsync(HyperVInstantHost host, string parent, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        return (await RunAsync(host.Agent, new HyperVCommand { Op = HyperVOps.MakeFolder, Path = parent, Name = HyperVStorage.SafeName(name) }, cancellationToken)
            .ConfigureAwait(false)).Path ?? throw new InvalidDataException($"The host agent on {host.Agent.Host.ComputerName} made no folder in {parent}.");
    }

    public async Task<HyperVInstant> InstantAsync(HyperVInstantHost host, HyperVCommand command, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(command);
        return (await RunAsync(host.Agent, command, cancellationToken, timeout).ConfigureAwait(false)).Instant
            ?? throw new InvalidDataException($"The host agent on {host.Agent.Host.ComputerName} answered {command.Op} without the instant recovery's state (is it older than the server?).");
    }

    public async Task<(string VmId, IReadOnlyList<string> Warnings)> CreateVmAsync(
        HyperVInstantHost host, HyperVInstantPlan plan, string name, string folder, IReadOnlyDictionary<string, int> diskNumbers, bool connectNics, IOperationLog log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(diskNumbers);
        ArgumentNullException.ThrowIfNull(log);
        var config = plan.Config ?? throw new InvalidOperationException($"{name} has no VM configuration to create it from.");

        // The disks in the VM's slots by their key; a disk of a computer has no slot in a configuration, so it takes the next one on SCSI 0.
        var disks = new List<HyperVDiskDefinition>();
        var next = 0;
        foreach (var disk in plan.Disks)
        {
            var slot = config.Vm.Disks.FirstOrDefault(d => d.Key == disk.Key);
            disks.Add(slot is null
                ? new HyperVDiskDefinition(disk.Key, "SCSI", 0, next++, string.Empty, diskNumbers[disk.Key])
                : new HyperVDiskDefinition(disk.Key, slot.ControllerType, slot.Controller, slot.Location, string.Empty, diskNumbers[disk.Key]));
        }

        var definition = new HyperVVmDefinition(
            name, folder, config.Vm.Generation, config.Vm.ProcessorCount, config.Vm.MemoryBytes, config.Vm.SecureBoot, config.Vm.SecureBootTemplateId,
            [.. disks.OrderBy(d => d.Key, StringComparer.Ordinal)], plan.Nics, false, config.Vm.Notes)
        {
            ConnectNics = connectNics,
            DynamicMemory = config.Vm.DynamicMemory,
            MemoryMinimumBytes = config.Vm.MemoryMinimumBytes,
            MemoryMaximumBytes = config.Vm.MemoryMaximumBytes,
        };
        var state = HyperVGuestStateTransfer.Usable(config, plan.FromComputer, host.Agent, name, log);
        if (state is null)
        {
            // It starts with the host's Secure Boot template, which may lack the CA its boot manager needs (spec 2026-12-14-1553, E).
            definition = HyperVSecureBoot.Apply(definition, host.Agent.Host, plan.BootManager, log);
        }

        HyperVResult defined;
        try
        {
            defined = await RunAsync(host.Agent, new HyperVCommand { Op = HyperVOps.DefineVm, Define = definition }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The host may have created the VM before the failure (its answer lost on the way): found by its name where
            // New-VM keeps its configuration, it is removed before its disks go.
            await RemoveLeftoverVmAsync(host, name, folder).ConfigureAwait(false);
            throw;
        }

        var vmId = defined.VmId ?? throw new InvalidDataException($"The host agent on {host.Agent.Host.ComputerName} created no VM {name}.");

        // The backed-up UEFI variables before the first start (the vTPM's contents would need the import a restore does: the
        // instant VM is defined around the presented disks, so a vTPM comes back new and empty, with a warning).
        if (state is not null)
        {
            await HyperVGuestStateTransfer.RestoreLoggedAsync(this, host.Agent, vmId, name, folder, state,
                "an instant recovery creates the VM around the presented disks instead of importing the backed-up configuration (a full restore keeps them on hosts " +
                "that hold the original's key protector guardian)", log, cancellationToken).ConfigureAwait(false);
        }

        return (vmId, defined.Warnings ?? []);
    }

    private async Task RemoveLeftoverVmAsync(HyperVInstantHost host, string name, string folder)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var vms = (await RunAsync(host.Agent, new HyperVCommand { Op = HyperVOps.Inventory }, timeout.Token).ConfigureAwait(false)).Vms ?? [];
            string[] places = [folder.TrimEnd('\\', '/'), HyperVStorage.Join(folder, name).TrimEnd('\\', '/')];
            if (vms.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)
                                        && places.Contains(v.ConfigurationPath.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase)) is { } leftover)
            {
                await RunAsync(host.Agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = leftover.Id, State = HyperVStates.Remove }, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or OperationCanceledException)
        {
            // The start's failure is what counts; a VM that is still there shows in Hyper-V Manager without its disks.
        }
    }

    public Task SetStateAsync(HyperVInstantHost host, string vmId, string state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        return RunAsync(host.Agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = vmId, State = state }, cancellationToken);
    }

    public async Task<HyperVVm?> GetVmAsync(HyperVInstantHost host, string vmId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        var result = await RunAsync(host.Agent, new HyperVCommand { Op = HyperVOps.Inventory, VmId = vmId }, cancellationToken).ConfigureAwait(false);
        return (result.Vms ?? []).FirstOrDefault(v => string.Equals(v.Id, vmId, StringComparison.OrdinalIgnoreCase));
    }
}
