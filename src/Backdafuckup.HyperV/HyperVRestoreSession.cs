using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;

namespace Backdafuckup.HyperV;

/// <summary>
/// A restore to Hyper-V as a new VM or to the original location (spec 2026-12-13-2014, D). The target host's agent
/// creates a folder for the VM on the chosen storage (a CSV or a volume of the host), writes each disk into a new dynamic
/// VHDX file there (only the restore point's data, unwritten blocks stay unallocated), and then creates the VM from the
/// backed-up configuration around these files; on a CSV of a cluster it becomes a highly available role. Disposing
/// without <see cref="CompleteAsync"/> removes only what this restore created: its VM and its disk files, and gives a
/// replaced original its name back.
/// </summary>
internal sealed partial class HyperVRestoreSession : IVmRestoreSession
{
    private readonly HyperVHypervisorSession _owner;
    private readonly VmRestorePlan _plan;
    private readonly IOperationLog _log;
    private readonly IArtifactLedger _ledger;
    private readonly HyperVVmConfig? _config;
    private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _diskPaths = new(StringComparer.Ordinal);
    private readonly List<(string Path, Guid Artifact)> _created = [];
    private readonly SemaphoreSlim _lock = new(1, 1);
    private HyperVHostAgent? _target;
    private string? _vmId;
    private Guid? _vmArtifact;
    private (string Id, string Name, HyperVHostAgent Agent)? _replaced;
    private bool _completed;

    public HyperVRestoreSession(HyperVHypervisorSession owner, VmRestorePlan plan, IOperationLog log, IArtifactLedger ledger)
    {
        _owner = owner;
        _plan = plan;
        _log = log;
        _ledger = ledger;
        // A computer (P2V): the VM from its facts; otherwise the backed-up VM's own configuration.
        _config = plan.Machine is { } machine ? HyperVMachineConfig.Create(machine, plan.Manifest.Vm.Name, plan.Manifest.Source.VmId)
            : plan.Metadata.Format == HyperVArtifactKinds.MetadataFormat ? JsonSerializer.Deserialize<HyperVVmConfig>(plan.Metadata.Content) : null;
    }

    private HyperVVmConfig Config => _config ?? throw new InvalidOperationException($"The restore point's VM configuration is in format {_plan.Metadata.Format}, not a Hyper-V one.");

    private IReadOnlyList<string> OriginalIds => _plan.OriginalVmIds.Count > 0 ? _plan.OriginalVmIds : [_plan.Manifest.Source.VmId];

    private IEnumerable<(string Key, string Name, long Capacity)> DisksToCreate =>
        _plan.Manifest.Disks.Select(d => (d.Key, d.Name, d.CapacityBytes))
            .Concat(_plan.LeaveOutExcludedDisks ? [] : _plan.Manifest.ExcludedDisks.Select(d => (d.Key, d.Name, d.CapacityBytes)));

    public async Task<RestoreValidation> ValidateAsync(CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (_config is null)
        {
            errors.Add($"The restore point holds a VM configuration in format {_plan.Metadata.Format}; a Hyper-V restore needs {HyperVArtifactKinds.MetadataFormat}.");
            return new RestoreValidation(errors, warnings);
        }

        if (_plan.QuickRollback)
        {
            return await ValidateRollbackAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_plan.Machine is { } machine)
        {
            var (machineErrors, machineWarnings) = HyperVMachineConfig.Check(machine);
            errors.AddRange(machineErrors);
            warnings.AddRange(machineWarnings);
        }

        if (_plan.Resume)
        {
            errors.Add("Hyper-V VMs are backed up without memory: the VM can only be booted from its disks.");
        }

        HyperVTopology topology;
        try
        {
            topology = _owner.Topology();
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(ex.Message);
            return new RestoreValidation(errors, warnings);
        }

        var target = Target(topology, out var targetProblem);
        if (targetProblem is not null)
        {
            errors.Add(targetProblem);
            return new RestoreValidation(errors, warnings);
        }

        var needed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, name, capacity) in DisksToCreate)
        {
            if (!_plan.DiskStorage.TryGetValue(key, out var id) || string.IsNullOrEmpty(id))
            {
                errors.Add($"No target storage selected for disk {name}.");
                continue;
            }

            needed[id] = needed.GetValueOrDefault(id) + capacity;
        }

        foreach (var (id, bytes) in needed)
        {
            if (Storage(topology, target!, id) is not { } storage)
            {
                errors.Add(StorageProblem(topology, target!, id));
            }
            else if (storage.FreeBytes < bytes)
            {
                warnings.Add($"{storage.Name} has {storage.FreeBytes / (1L << 30)} GiB free, the restored disks are up to {bytes / (1L << 30)} GiB; " +
                             "they are created dynamic and take only the space of their data.");
            }
        }

        var switches = target!.Host.Switches ?? [];
        foreach (var network in NetworkMap().Values.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!switches.Contains(network, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"Host {target.Host.ComputerName} has no virtual switch '{network}' (it has {(switches.Count == 0 ? "none" : string.Join(", ", switches))}).");
            }
        }

        var original = _plan.Mode == RestoreMode.OriginalLocation ? await FindOriginalAsync(cancellationToken).ConfigureAwait(false) : null;
        if (original is { } existing && !_plan.ReplaceExisting)
        {
            errors.Add($"The original VM {existing.Vm.Name} ({existing.Vm.Id}) still exists on {existing.Agent.Host.ComputerName}. Choose 'Replace existing VM' or restore to another location.");
        }

        var vms = await AllVmsAsync(topology, cancellationToken).ConfigureAwait(false);
        var sameName = vms.Where(v => string.Equals(v.Vm.Name, _plan.VmName, StringComparison.OrdinalIgnoreCase) && !string.Equals(v.Vm.Id, original?.Vm.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var notOff = sameName.Where(v => v.Vm.State != "off").ToList();
        if (_plan.Mode == RestoreMode.OriginalLocation && notOff.Count > 0)
        {
            var running = notOff[0];
            errors.Add($"A VM named '{_plan.VmName}' ({running.Vm.Id} on {running.Agent.Host.ComputerName}, {running.Vm.State}) is not the backed-up VM ({_plan.Manifest.Source.VmId}) " +
                       "and is not off. Restore to another location, or shut it down or rename it first.");
        }
        else if (sameName.Count > 0)
        {
            warnings.Add($"A VM named '{_plan.VmName}' already exists.");
        }

        if (_plan.Mode == RestoreMode.AlternateLocation && !_plan.RegenerateMacs && vms.Any(v => OriginalIds.Contains(HyperVHypervisorSession.NativeId(v.Vm.Id), StringComparer.OrdinalIgnoreCase)))
        {
            warnings.Add("The original VM exists on this connection; keeping its MAC addresses creates duplicate MACs on the network.");
        }

        return new RestoreValidation(errors, warnings);
    }

    public async Task<IDiskWriter> CreateDiskAsync(RestoreDiskTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_plan.QuickRollback)
        {
            return await RollbackDiskAsync(target, cancellationToken).ConfigureAwait(false);
        }
        var (agent, path, artifact) = await CreateFileAsync(target, cancellationToken).ConfigureAwait(false);
        IProxyDisk? file = null;
        try
        {
            file = await _owner.Hosts.OpenFileAsync(agent.ProxyId, path, CreateRequest(target), cancellationToken).ConfigureAwait(false);
            var writer = await file.OpenWriterAsync(4, 8, cancellationToken).ConfigureAwait(false);
            _log.Info($"Created disk {target.Name} as {path} ({Bytes(target.CapacityBytes)}, dynamic) on {agent.Host.ComputerName}; writing it through the host agent.");
            return new FileWriter(this, writer, file, path, target.CapacityBytes);
        }
        catch
        {
            if (file is not null)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }

            await DeleteQuietlyAsync(agent, path, artifact).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A disk left out of the backup: an empty VHDX of its size.</summary>
    public async Task<string> CreateEmptyDiskAsync(RestoreDiskTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_plan.QuickRollback)
        {
            return await LeaveDiskAsync(target, cancellationToken).ConfigureAwait(false);
        }
        var (agent, path, artifact) = await CreateFileAsync(target, cancellationToken).ConfigureAwait(false);
        try
        {
            var file = await _owner.Hosts.OpenFileAsync(agent.ProxyId, path, CreateRequest(target), cancellationToken).ConfigureAwait(false);
            await file.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            await DeleteQuietlyAsync(agent, path, artifact).ConfigureAwait(false);
            throw;
        }

        _log.Info($"Created the empty disk {target.Name} as {path} ({Bytes(target.CapacityBytes)}): it was not in the backup.");
        return path;
    }

    public async Task<RestoredVm> CreateVmAsync(IReadOnlyDictionary<string, string> sourceToNewDiskId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceToNewDiskId);
        if (_plan.QuickRollback)
        {
            return await FinishRollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        var config = Config;
        var topology = _owner.Topology();
        var target = Target(topology, out var problem) ?? throw new InvalidOperationException(problem);
        var original = await FindOriginalAsync(cancellationToken).ConfigureAwait(false);
        if (_plan.Mode == RestoreMode.OriginalLocation && _plan.ReplaceExisting && original is { } existing)
        {
            await ReplaceOriginalAsync(existing.Agent, existing.Vm, cancellationToken).ConfigureAwait(false);
        }

        // The disks in the VM's slots, by their key (two disks may share a virtual disk id, a key is unique).
        var disks = new List<HyperVDiskDefinition>();
        foreach (var disk in config.Vm.Disks.Where(d => _diskPaths.ContainsKey(d.Key)).OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            disks.Add(new HyperVDiskDefinition(disk.Key, disk.ControllerType, disk.Controller, disk.Location, _diskPaths[disk.Key]));
        }

        foreach (var disk in config.Vm.Disks.Where(d => d.Kind == "passthrough"))
        {
            _log.Warning($"The pass-through disk {disk.Key} of {config.Vm.Name} was not backed up; {_plan.VmName} is created without it.");
        }

        var connect = ConnectNics(originalExists: _plan.Mode == RestoreMode.AlternateLocation && original is not null);
        var map = NetworkMap();
        var nics = config.Vm.Nics.Select((n, i) =>
        {
            // A computer's NICs are keyed "0", "1", … (MachineVmSpec) and get new MAC addresses.
            var device = _plan.Machine is { } machine ? machine.Nics[i].Key : HyperVHypervisorSession.NicDevice(config.Vm.Nics, i);
            var switchName = map.TryGetValue(device, out var mapped) ? mapped : n.SwitchName;
            // The adapter keeps its device id, so that the guest keeps its settings (a static IP address), as on vSphere where the
            // adapter keeps its PCI slot.
            return new HyperVNicDefinition(
                n.Name, _plan.RegenerateMacs || _plan.Machine is not null ? null : n.Mac, string.IsNullOrEmpty(switchName) ? null : switchName, n.VlanId,
                _plan.Machine is null ? n.DeviceId : null);
        }).ToList();

        var folder = _folders.Values.FirstOrDefault() ?? throw new InvalidOperationException($"No disk of {config.Vm.Name} was restored, so there is no folder for the VM.");
        var shared = _plan.DiskStorage.Values.Where(s => s.Length > 0).All(s => HyperVStorage.Parse(s).Host is null);
        var clustered = topology.Cluster is not null && shared;
        var definition = new HyperVVmDefinition(
            _plan.VmName, ConfigFolder(folder), config.Vm.Generation, config.Vm.ProcessorCount, config.Vm.MemoryBytes, config.Vm.SecureBoot, config.Vm.SecureBootTemplateId,
            disks, nics, clustered, config.Vm.Notes)
        {
            BiosGuid = _plan.Mode == RestoreMode.OriginalLocation ? config.Vm.BiosGuid : null,
            ConnectNics = connect,
            DynamicMemory = config.Vm.DynamicMemory,
            MemoryMinimumBytes = config.Vm.MemoryMinimumBytes,
            MemoryMaximumBytes = config.Vm.MemoryMaximumBytes,
        };

        var guestState = HyperVGuestStateTransfer.Usable(config, _plan.Machine is not null, target, _plan.VmName, _log);
        if (guestState is null)
        {
            // It starts with the host's Secure Boot template, which may lack the CA its boot manager needs (spec 2026-12-14-1553, E).
            definition = HyperVSecureBoot.Apply(definition, target.Host, _plan.BootManager, _log);
        }
        _vmArtifact = await _ledger.RecordAsync(HyperVArtifactKinds.RestoredVm, string.Empty, target.ProxyId.ToString("D"),
            HyperVHypervisorSession.Json(new { host = target.Host.ComputerName, name = _plan.VmName }), cancellationToken).ConfigureAwait(false);
        string id;
        IReadOnlyList<string> warnings;
        string? lostTpm = null;
        (string Id, IReadOnlyList<string> Warnings)? imported = null;
        if (guestState is { HasVtpm: true })
        {
            // A vTPM keeps its contents only with the VM's own configuration: the checkpoint's files are imported (spike H6).
            (imported, lostTpm) = HyperVGuestStateTransfer.ImportFiles(guestState) is null
                ? (null, "the restore point holds only its guest state file, not the configuration its vTPM needs")
                : await ImportAsync(target, definition with { Path = folder }, folder, guestState, cancellationToken).ConfigureAwait(false);
        }

        if (imported is { } done)
        {
            (id, warnings) = done;
        }
        else
        {
            try
            {
                var defined = await _owner.RunAsync(target, new HyperVCommand { Op = HyperVOps.DefineVm, Define = definition }, cancellationToken).ConfigureAwait(false);
                id = defined.VmId ?? throw new InvalidDataException($"The host agent on {target.Host.ComputerName} created no VM {_plan.VmName}.");
                warnings = defined.Warnings ?? [];
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The host may have created the VM before the failure (its answer lost on the way): found by its name in this
                // restore's folder, it is removed with the disks.
                _vmId = await LeftoverVmAsync(target, folder).ConfigureAwait(false);
                throw;
            }
        }

        _vmId = id;
        await _ledger.UpdateAsync(_vmArtifact.Value, ArtifactState.Active, id, cancellationToken).ConfigureAwait(false);
        var created = await _owner.FindVmAsync(id, cancellationToken).ConfigureAwait(false);
        var from = imported is not null ? $"by importing the configuration of {config.Vm.Name}'s recovery checkpoint from the backup (with a new VM id)"
            : _plan.Machine is null ? $"from the backed-up configuration of {config.Vm.Name}" : $"from the facts of the computer {config.Vm.Name}";
        _log.Info($"Created VM '{_plan.VmName}' ({HyperVHypervisorSession.NativeId(id)}, generation {config.Vm.Generation}, BIOS GUID {HyperVHypervisorSession.NativeId(created?.Vm.BiosGuid)}) " +
                  $"on {target.Host.ComputerName} {from}" +
                  $"{(clustered ? $", as a highly available role of cluster {topology.Cluster!.Name}" : string.Empty)}; its files are in {folder}.");
        if (imported is not null)
        {
            _log.Info($"The vTPM of {_plan.VmName} keeps its contents (the original's key protector unwraps on {target.Host.ComputerName}), and its UEFI variables " +
                      $"(Secure Boot keys, boot entries) are restored. It starts only on hosts that hold the original's key protector guardian" +
                      $"{(clustered ? "; a failover or live migration needs that guardian on every node of the cluster" : string.Empty)}.");
        }
        else if (guestState is not null)
        {
            await HyperVGuestStateTransfer.RestoreLoggedAsync(_owner, target, id, _plan.VmName, folder, guestState, lostTpm, _log, cancellationToken).ConfigureAwait(false);
        }

        foreach (var warning in warnings)
        {
            // The cluster's own check of the new role (an unconnected NIC, a switch missing on another node): it says what to look at, the VM is there.
            _log.Info($"Failover cluster {topology.Cluster?.Name} about the role {_plan.VmName}: {warning}");
        }
        return new RestoredVm(HyperVHypervisorSession.NativeId(id), _plan.VmName);
    }

    public async Task<RestoredVm> CompleteAsync(CancellationToken cancellationToken)
    {
        if (_plan.QuickRollback)
        {
            return await CompleteRollbackAsync(cancellationToken).ConfigureAwait(false);
        }

        var id = _vmId ?? throw new InvalidOperationException("CreateVmAsync must be called first.");
        var target = _target!;
        if (_replaced is { } replaced && _plan.DeleteReplaced)
        {
            await _owner.RunAsync(replaced.Agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = replaced.Id, State = HyperVStates.Delete }, cancellationToken,
                TimeSpan.FromHours(2)).ConfigureAwait(false);
            _log.Info($"Deleted the replaced VM {replaced.Name} ({HyperVHypervisorSession.NativeId(replaced.Id)}) with its checkpoints and disk files.");
        }

        // From here on the restore is final.
        _completed = true;
        foreach (var (_, artifact) in _created)
        {
            await _ledger.UpdateAsync(artifact, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);
        }

        await _ledger.UpdateAsync(_vmArtifact!.Value, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);
        if (_plan.PowerOn)
        {
            _log.Info($"Starting the restored VM {_plan.VmName}.");
            await RestorePowerOn.StartAsync(() => _owner.RunAsync(target, new HyperVCommand { Op = HyperVOps.SetState, VmId = id, State = HyperVStates.Start }, cancellationToken),
                _plan.VmName, $"Hyper-V host {target.Host.ComputerName}", _log, cancellationToken).ConfigureAwait(false);
        }

        return new RestoredVm(HyperVHypervisorSession.NativeId(id), _plan.VmName, ReplacedVmId: _replaced is { } r ? HyperVHypervisorSession.NativeId(r.Id) : null);
    }

    /// <summary>The id of a VM named like the restored one whose configuration is in <paramref name="folder"/>, if the host has one.</summary>
    private async Task<string?> LeftoverVmAsync(HyperVHostAgent target, string folder)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var vms = (await _owner.RunAsync(target, new HyperVCommand { Op = HyperVOps.Inventory }, timeout.Token).ConfigureAwait(false)).Vms ?? [];
            // New-VM -Path keeps the configuration in the VM's folder below that path (the restore's folder).
            string[] places = [folder.TrimEnd('\\', '/'), ConfigFolder(folder).TrimEnd('\\', '/')];
            return vms.FirstOrDefault(v => string.Equals(v.Name, _plan.VmName, StringComparison.OrdinalIgnoreCase) && v.Id != _replaced?.Id &&
                                           places.Contains(v.ConfigurationPath.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase))?.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning($"Looking for a half-created VM {_plan.VmName} on {target.Host.ComputerName} failed: {ex.Message}");
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_plan.QuickRollback)
        {
            if (!_completed)
            {
                await UndoRollbackAsync().ConfigureAwait(false);
            }

            _lock.Dispose();
            return;
        }

        if (!_completed && (_created.Count > 0 || _vmId is not null || _replaced is not null))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var clean = true;
            if (_vmId is { } id && _target is { } target)
            {
                clean &= await TryAsync(() => _owner.RunAsync(target, new HyperVCommand { Op = HyperVOps.SetState, VmId = id, State = HyperVStates.Remove }, timeout.Token),
                    $"removing the VM {_plan.VmName}").ConfigureAwait(false);
            }

            foreach (var (path, artifact) in _created)
            {
                clean &= await TryAsync(() => _owner.RunAsync(_target!, new HyperVCommand { Op = HyperVOps.DeleteFile, Path = path }, timeout.Token), $"deleting {path}").ConfigureAwait(false);
                await _ledger.UpdateAsync(artifact, clean ? ArtifactState.Done : ArtifactState.CleanupPending, null, CancellationToken.None).ConfigureAwait(false);
            }

            if (_vmArtifact is { } vmArtifact)
            {
                await _ledger.UpdateAsync(vmArtifact, clean ? ArtifactState.Done : ArtifactState.CleanupPending, null, CancellationToken.None).ConfigureAwait(false);
            }

            if (_replaced is { } replaced)
            {
                if (await TryAsync(() => _owner.RunAsync(replaced.Agent, new HyperVCommand { Op = HyperVOps.Rename, VmId = replaced.Id, Name = replaced.Name }, timeout.Token),
                        $"giving {replaced.Name} its name back").ConfigureAwait(false))
                {
                    _log.Info($"Restore failed; the original VM {replaced.Name} keeps its name again (it was shut down).");
                }
            }

            if (clean)
            {
                _log.Info($"Removed the partially restored {(_vmId is not null ? "VM and " : null)}disks{(_folders.Count > 0 ? $" (the folder {string.Join(", ", _folders.Values)} stays)" : string.Empty)}.");
            }
            else
            {
                _log.Warning("Cleanup after the failed restore was incomplete; leftovers are removed automatically later.");
            }
        }

        _lock.Dispose();
    }

    /// <summary>The host the VM is restored to: as asked, else where it was, else the first node (or the only host).</summary>
    private HyperVHostAgent? Target(HyperVTopology topology, out string? problem)
    {
        problem = null;
        if (_target is not null)
        {
            return _target;
        }

        var wanted = string.IsNullOrEmpty(_plan.TargetHostId) ? Config.Host : _plan.TargetHostId;
        var agent = topology.Agents.FirstOrDefault(a => string.Equals(a.Host.ComputerName, wanted, StringComparison.OrdinalIgnoreCase));
        if (agent is null && !string.IsNullOrEmpty(_plan.TargetHostId))
        {
            problem = $"Target host {_plan.TargetHostId} is not a host of {_owner.Address} ({string.Join(", ", topology.Agents.Select(a => a.Host.ComputerName))}).";
            return null;
        }

        // A disk on a host's own volume decides the host.
        var onHost = _plan.DiskStorage.Values.Select(s => HyperVStorage.Parse(s).Host).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (agent is null && onHost.Count == 1)
        {
            agent = topology.Agents.FirstOrDefault(a => string.Equals(a.Host.ComputerName, onHost[0], StringComparison.OrdinalIgnoreCase));
        }

        return _target = agent ?? topology.Agents[0];
    }

    /// <summary>A storage the target host can use: a CSV of its cluster, or one of its own volumes.</summary>
    private static HyperVSharedVolume? Storage(HyperVTopology topology, HyperVHostAgent target, string id)
    {
        var (host, root) = HyperVStorage.Parse(id);
        return host is null
            ? topology.Cluster?.SharedVolumes.FirstOrDefault(v => string.Equals(v.Path, root, StringComparison.OrdinalIgnoreCase))
            : string.Equals(host, target.Host.ComputerName, StringComparison.OrdinalIgnoreCase)
                ? (target.Host.Volumes ?? []).FirstOrDefault(v => string.Equals(v.Path, root, StringComparison.OrdinalIgnoreCase))
                : null;
    }

    private static string StorageProblem(HyperVTopology topology, HyperVHostAgent target, string id)
    {
        var (host, root) = HyperVStorage.Parse(id);
        return host is not null && !string.Equals(host, target.Host.ComputerName, StringComparison.OrdinalIgnoreCase)
            ? $"{root} is a volume of {host}, but the VM is restored to {target.Host.ComputerName}: choose a volume of {target.Host.ComputerName} or a cluster shared volume."
            : $"Storage {id} is neither a cluster shared volume of {topology.Cluster?.Name ?? "this connection"} nor a volume of {target.Host.ComputerName}.";
    }

    private async Task<(HyperVHostAgent Agent, string Path, Guid Artifact)> CreateFileAsync(RestoreDiskTarget target, CancellationToken cancellationToken)
    {
        var topology = _owner.Topology();
        var agent = Target(topology, out var problem) ?? throw new InvalidOperationException(problem);
        var storage = Storage(topology, agent, target.StorageId)
            ?? throw new InvalidOperationException(StorageProblem(topology, agent, target.StorageId));
        var folder = await FolderAsync(agent, storage.Path, cancellationToken).ConfigureAwait(false);
        string path;
        lock (_created)
        {
            var index = _created.Count;
            path = HyperVStorage.Join(folder, "Virtual Hard Disks",
                $"{HyperVStorage.SafeName(_plan.VmName)}{(index == 0 ? string.Empty : "_" + index.ToString(CultureInfo.InvariantCulture))}.vhdx");
            _diskPaths[target.DiskKey] = path;
        }

        var artifact = await _ledger.RecordAsync(HyperVArtifactKinds.RestoredDisk, path, agent.ProxyId.ToString("D"),
            HyperVHypervisorSession.Json(new { host = agent.Host.ComputerName }), cancellationToken).ConfigureAwait(false);
        lock (_created)
        {
            _created.Add((path, artifact));
        }

        return (agent, path, artifact);
    }

    /// <summary>The restored VM's folder on a storage: its name, or with _1, _2, … when that exists already.</summary>
    private async Task<string> FolderAsync(HyperVHostAgent agent, string root, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_folders.TryGetValue(root, out var known))
            {
                return known;
            }

            var folder = (await _owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.MakeFolder, Path = root, Name = HyperVStorage.SafeName(_plan.VmName) }, cancellationToken)
                .ConfigureAwait(false)).Path ?? throw new InvalidDataException($"The host agent on {agent.Host.ComputerName} made no folder in {root}.");
            return _folders[root] = folder;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Where New-VM puts the configuration: it adds a folder named after the VM to the path, so the VM's own folder's
    /// parent when that folder has the VM's name (no _1), else the folder itself.
    /// </summary>
    private string ConfigFolder(string folder)
    {
        var cut = folder.TrimEnd('\\', '/').LastIndexOfAny(['\\', '/']);
        return cut > 0 && string.Equals(folder[(cut + 1)..], _plan.VmName, StringComparison.Ordinal) ? folder[..cut] : folder;
    }

    /// <summary>The new file keeps the virtual disk id at the original location (a new one for a copy) and the disk's sector sizes.</summary>
    private VhdxCreateRequest CreateRequest(RestoreDiskTarget target)
    {
        var disk = Config.Vm.Disks.FirstOrDefault(d => d.Key == target.DiskKey);
        var diskId = _plan.Mode == RestoreMode.OriginalLocation && Guid.TryParse(disk?.DiskId, out var original) ? original : Guid.NewGuid();
        return new VhdxCreateRequest(target.CapacityBytes, diskId, disk?.LogicalSectorSize ?? 512, disk?.PhysicalSectorSize ?? 4096);
    }

    /// <summary>The target switch per NIC device as asked (an empty one: not connected).</summary>
    private IReadOnlyDictionary<string, string> NetworkMap() => _plan.NetworkMap;

    /// <summary>Whether the NICs start connected: as asked; else a copy whose original still exists starts disconnected.</summary>
    private bool ConnectNics(bool originalExists)
    {
        if (_plan.ConnectNics is { } asked)
        {
            if (!asked)
            {
                _log.Info($"The NICs of {_plan.VmName} start without a switch, as asked.");
            }

            return asked;
        }

        if (_plan.Machine is not null)
        {
            _log.Info($"The NICs of {_plan.VmName} start without a switch: the computer {_plan.Manifest.Vm.Name} may still be on the network with the same name and addresses. " +
                      "Connect them in Hyper-V once that is sorted out.");
            return false;
        }

        if (originalExists)
        {
            _log.Info($"The NICs of {_plan.VmName} start without a switch: the original VM still exists, and the copy would come up with its network settings " +
                      "(IP addresses, host name). Connect them in Hyper-V once that is sorted out.");
            return false;
        }

        return true;
    }

    private async Task<(HyperVHostAgent Agent, HyperVVm Vm)?> FindOriginalAsync(CancellationToken cancellationToken)
    {
        foreach (var id in OriginalIds.Reverse())
        {
            if (await _owner.FindVmAsync(id, cancellationToken).ConfigureAwait(false) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private async Task<List<(HyperVHostAgent Agent, HyperVVm Vm)>> AllVmsAsync(HyperVTopology topology, CancellationToken cancellationToken)
    {
        var all = new List<(HyperVHostAgent, HyperVVm)>();
        foreach (var agent in topology.Agents)
        {
            all.AddRange(((await _owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.Inventory }, cancellationToken).ConfigureAwait(false)).Vms ?? []).Select(v => (agent, v)));
        }

        return all;
    }

    private async Task ReplaceOriginalAsync(HyperVHostAgent agent, HyperVVm original, CancellationToken cancellationToken)
    {
        if (original.State != "off")
        {
            _log.Info($"Shutting down the original VM {original.Name}.");
            try
            {
                await _owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = original.Id, State = HyperVStates.Shutdown }, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _log.Warning($"A clean shutdown of {original.Name} is not possible ({ex.Message}); turning it off.");
                await _owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = original.Id, State = HyperVStates.TurnOff }, cancellationToken).ConfigureAwait(false);
            }
        }

        var replacedName = $"{original.Name} (replaced {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)})";
        await _owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.Rename, VmId = original.Id, Name = replacedName }, cancellationToken).ConfigureAwait(false);
        _replaced = (original.Id, original.Name, agent);
        _log.Info($"The original VM is renamed to '{replacedName}' and stays off.");
    }

    private async Task DeleteQuietlyAsync(HyperVHostAgent agent, string path, Guid artifact)
    {
        var deleted = await TryAsync(() => _owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.DeleteFile, Path = path }, CancellationToken.None), $"deleting {path}")
            .ConfigureAwait(false);
        await _ledger.UpdateAsync(artifact, deleted ? ArtifactState.Done : ArtifactState.CleanupPending, null, CancellationToken.None).ConfigureAwait(false);
        lock (_created)
        {
            _created.RemoveAll(c => c.Artifact == artifact);
        }
    }

    private async Task<bool> TryAsync(Func<Task> action, string what)
    {
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or OperationCanceledException or InvalidDataException)
        {
            _log.Warning($"Cleanup: {what} failed ({ex.Message}).");
            return false;
        }
    }

    private static string Bytes(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.CurrentCulture) + " GiB"
        : (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.CurrentCulture) + " MiB";

    /// <summary>
    /// Writes a restored disk through the host agent: only the image's data regions, in pieces of up to 1 MiB, several at
    /// once; pieces of zeros stay unallocated in the new dynamic VHDX. Closing it completes the file on the host.
    /// </summary>
    private sealed class FileWriter(HyperVRestoreSession session, IDiskBlockWriter writer, IProxyDisk file, string path, long capacity) : IDiskWriter
    {
        private const int Piece = 1 << 20;
        private long _transferred;
        private int _closed;

        public string DiskId => path;

        public long Capacity => capacity;

        public DiskWriterCapabilities Capabilities => DiskWriterCapabilities.RandomAccess | DiskWriterCapabilities.SkipsZeroRegions;

        public long TransferredBytes => Interlocked.Read(ref _transferred);

        public async Task WriteAsync(IDiskImageSource image, IProgress<long>? processed, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(image);
            var pieces = new List<(long Offset, int Length)>();
            foreach (var extent in image.DataExtents)
            {
                for (var offset = extent.Offset; offset < extent.Offset + extent.Length; offset += Piece)
                {
                    pieces.Add((offset, (int)Math.Min(Piece, extent.Offset + extent.Length - offset)));
                }
            }

            var done = image.Capacity - pieces.Sum(p => (long)p.Length);
            processed?.Report(done);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(writer.MaxConcurrentRequests, 1, 16), CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(pieces, options, async (piece, ct) =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(piece.Length);
                try
                {
                    var memory = buffer.AsMemory(0, piece.Length);
                    await image.ReadAsync(piece.Offset, memory, ct).ConfigureAwait(false);
                    if (memory.Span.IndexOfAnyExcept((byte)0) >= 0)
                    {
                        await writer.WriteAsync(piece.Offset, memory, ct).ConfigureAwait(false);
                        Interlocked.Add(ref _transferred, piece.Length);
                    }

                    processed?.Report(Interlocked.Add(ref done, piece.Length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            try
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                // Closing the handle completes the VHDX on the host (its BAT and headers).
                try
                {
                    await file.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
                {
                    session._log.Warning($"{path}: closing it on the host failed ({ex.Message}).");
                    throw;
                }
            }
        }
    }
}
