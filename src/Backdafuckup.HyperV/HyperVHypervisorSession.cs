using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;

namespace Backdafuckup.HyperV;

/// <summary>
/// One Hyper-V connection (a host or a failover cluster) through its host agents: inventory, backups, the clean-up of
/// what an interrupted backup left behind, and the reference points superseded restore points no longer need.
/// </summary>
public sealed partial class HyperVHypervisorSession : IHypervisorSession, IVmDiskSource, IHyperVInstantPlatform
{
    private readonly HyperVProvider _provider;
    private readonly ConnectionSettings _settings;

    internal HyperVHypervisorSession(HyperVProvider provider, ConnectionSettings settings)
    {
        _provider = provider;
        _settings = settings;
        var topology = HyperVTopology.Resolve(provider.Hosts, settings.Address);
        Platform = topology.Agents.Count > 0
            ? topology.Platform(settings.Address)
            : new PlatformInfo($"hyperv:{settings.Address.ToLowerInvariant()}", settings.Address, settings.Address, "Hyper-V", string.Empty);
    }

    public PlatformInfo Platform { get; }

    internal HyperVOptions Options => _provider.Options;

    internal IHyperVHosts Hosts => _provider.Hosts;

    internal string Address => _settings.Address;

    /// <summary>The connection's host agents now; throws when the host, or a node of the cluster, has none.</summary>
    internal HyperVTopology Topology() => HyperVTopology.Resolve(_provider.Hosts, _settings.Address).Usable();

    internal Task<HyperVResult> RunAsync(HyperVHostAgent agent, HyperVCommand command, CancellationToken cancellationToken, TimeSpan? timeout = null) =>
        _provider.Hosts.RunAsync(agent.ProxyId, command, timeout ?? Options.CommandTimeout, cancellationToken);

    /// <summary>The VM and the host that has it registered (in a cluster: its owner node now), or null.</summary>
    internal async Task<(HyperVHostAgent Agent, HyperVVm Vm)?> FindVmAsync(string vmId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(vmId, out _))
        {
            // Hyper-V VM ids are GUIDs; a computer's id or a vSphere moref (a computer or VM restored here) names none.
            return null;
        }

        var topology = Topology();
        var answers = await Task.WhenAll(topology.Agents.Select(async agent =>
            (Agent: agent, Vms: (await RunAsync(agent, new HyperVCommand { Op = HyperVOps.Inventory, VmId = vmId }, cancellationToken).ConfigureAwait(false)).Vms ?? []))).ConfigureAwait(false);
        foreach (var (agent, vms) in answers)
        {
            if (vms.FirstOrDefault(v => string.Equals(v.Id, vmId, StringComparison.OrdinalIgnoreCase)) is { } vm)
            {
                return (agent, vm);
            }
        }

        return null;
    }

    public async Task<Inventory> GetInventoryAsync(CancellationToken cancellationToken)
    {
        var topology = Topology();
        var answers = await Task.WhenAll(topology.Agents.Select(async agent =>
            (Agent: agent, Result: await RunAsync(agent, new HyperVCommand { Op = HyperVOps.Inventory }, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
        var items = new List<InventoryItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (agent, result) in answers)
        {
            var host = result.Host ?? agent.Host;
            items.Add(new InventoryItem(InventoryKind.Host, host.ComputerName, host.ComputerName, null, Properties(
                ("fqdn", host.Fqdn),
                ("address", host.Fqdn),
                ("osVersion", host.OsVersion),
                ("cluster", host.Cluster?.Name),
                ("agent", agent.ProxyName))));
            foreach (var vm in result.Vms ?? [])
            {
                // A clustered VM is reported by its owner only; should two nodes report it during a migration, the first one counts.
                if (!seen.Add(vm.Id))
                {
                    continue;
                }

                items.Add(new InventoryItem(InventoryKind.Vm, NativeId(vm.Id), vm.Name, host.ComputerName, Properties(
                    ("powerState", vm.State),
                    ("vcpus", vm.ProcessorCount.ToString(CultureInfo.InvariantCulture)),
                    ("memoryBytes", vm.MemoryBytes.ToString(CultureInfo.InvariantCulture)),
                    ("diskCount", vm.Disks.Count(d => d.Kind is "vhdx" or "vhd" or "passthrough").ToString(CultureInfo.InvariantCulture)),
                    ("diskBytes", vm.Disks.Sum(d => d.VirtualSize).ToString(CultureInfo.InvariantCulture)),
                    // Resilient change tracking: for VHDX files (Windows Server 2016 or later); a VHD or pass-through disk is read fully each time.
                    ("cbtEnabled", vm.Disks.Where(d => d.Kind is "vhdx" or "vhd" or "passthrough").All(d => d.Kind == "vhdx").ToString()),
                    ("generation", vm.Generation.ToString(CultureInfo.InvariantCulture)),
                    ("configurationVersion", vm.ConfigurationVersion),
                    ("secureBoot", vm.SecureBoot.ToString()),
                    ("clustered", vm.Clustered.ToString()),
                    ("host", host.ComputerName),
                    ("path", vm.ConfigurationPath),
                    ("vssIntegration", vm.VssIntegration.ToString()),
                    ("description", vm.Notes),
                    ("biosUuid", NativeId(vm.BiosGuid)))));
            }
        }

        if (topology.Cluster is { } cluster)
        {
            foreach (var volume in cluster.SharedVolumes)
            {
                items.Add(new InventoryItem(InventoryKind.Storage, volume.Path, volume.Name, null, Properties(
                    ("type", "csv"),
                    ("path", volume.Path),
                    ("shared", "True"),
                    ("sizeBytes", volume.SizeBytes.ToString(CultureInfo.InvariantCulture)),
                    ("freeBytes", volume.FreeBytes.ToString(CultureInfo.InvariantCulture)),
                    ("physicalSize", volume.SizeBytes.ToString(CultureInfo.InvariantCulture)),
                    ("physicalUtilisation", (volume.SizeBytes - volume.FreeBytes).ToString(CultureInfo.InvariantCulture)))));
            }
        }

        // Each host's own volumes (restored VMs can go there, outside the cluster) and its virtual switches.
        var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (agent, result) in answers)
        {
            var host = result.Host ?? agent.Host;
            foreach (var volume in host.Volumes ?? [])
            {
                items.Add(new InventoryItem(InventoryKind.Storage, HyperVStorage.HostVolume(host.ComputerName, volume.Path), $"{volume.Name} on {host.ComputerName}", host.ComputerName, Properties(
                    ("type", "volume"),
                    ("path", volume.Path),
                    ("host", host.ComputerName),
                    ("shared", "False"),
                    ("sizeBytes", volume.SizeBytes.ToString(CultureInfo.InvariantCulture)),
                    ("freeBytes", volume.FreeBytes.ToString(CultureInfo.InvariantCulture)),
                    ("physicalSize", volume.SizeBytes.ToString(CultureInfo.InvariantCulture)),
                    ("physicalUtilisation", (volume.SizeBytes - volume.FreeBytes).ToString(CultureInfo.InvariantCulture)))));
            }

            foreach (var name in host.Switches ?? [])
            {
                if (switches.Add(name))
                {
                    items.Add(new InventoryItem(InventoryKind.Network, name, name, topology.Cluster is null ? host.ComputerName : null, Properties(("type", "vswitch"))));
                }
            }
        }

        return new Inventory(Platform, items);
    }

    public async Task<StorageState> GetStorageStateAsync(CancellationToken cancellationToken)
    {
        var topology = Topology();
        var storages = topology.Cluster?.SharedVolumes
            .Select(v => new StorageUsage(v.Path, v.Name, "csv", true, v.SizeBytes, v.SizeBytes - v.FreeBytes, 0, 0, 0, 0, 0))
            .ToList() ?? [];
        storages.AddRange(topology.Agents.SelectMany(a => (a.Host.Volumes ?? []).Select(v =>
            new StorageUsage(HyperVStorage.HostVolume(a.Host.ComputerName, v.Path), $"{v.Name} on {a.Host.ComputerName}", "volume", false, v.SizeBytes, v.SizeBytes - v.FreeBytes, 0, 0, 0, 0, 0))));
        var snapshots = new List<VmSnapshotInfo>();
        foreach (var agent in topology.Agents)
        {
            var artifacts = (await RunAsync(agent, new HyperVCommand { Op = HyperVOps.Artifacts }, cancellationToken).ConfigureAwait(false)).Artifacts ?? [];
            snapshots.AddRange(artifacts.Where(a => a.Kind == HyperVArtifact.Snapshot)
                .Select(a => new VmSnapshotInfo(a.Name, a.Name.StartsWith(HyperVArtifactKinds.CheckpointPrefix, StringComparison.Ordinal), a.Created)));
        }

        return new StorageState(storages, snapshots, 0, 0);
    }

    public async Task<IReadOnlyList<string>> GetGuestAddressesAsync(string vmId, CancellationToken cancellationToken) =>
        await FindVmAsync(vmId, cancellationToken).ConfigureAwait(false) is { } found
            ? [.. found.Vm.Nics.SelectMany(n => n.Addresses ?? []).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)]
            : [];

    /// <summary>The VM's disks in the order a backup takes them; pass-through disks are listed as not backed up.</summary>
    public async Task<IReadOnlyList<VmDiskInfo>?> GetVmDisksAsync(string vmNativeId, CancellationToken cancellationToken)
    {
        if (await FindVmAsync(vmNativeId, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return null;
        }

        var disks = found.Vm.Disks.Where(d => d.Kind is "vhdx" or "vhd" or "passthrough").OrderBy(d => d.Key, StringComparer.Ordinal).ToList();
        var boot = disks.FirstOrDefault(d => d.Kind is "vhdx" or "vhd")?.Key;
        return [.. disks.Select(d => new VmDiskInfo(d.Key, NativeId(d.DiskId), d.Path is { } p ? p[(p.LastIndexOfAny(['\\', '/']) + 1)..] : $"pass-through disk {d.Key}", d.VirtualSize,
            d.Key == boot, d.Path is { } q ? HyperVStorage.Of(q, found.Agent.Host)?.Name ?? q[..Math.Max(0, q.LastIndexOfAny(['\\', '/']))] : null,
            d.Kind == "passthrough" ? "a pass-through disk: Hyper-V checkpoints leave it out" : null))];
    }

    public async Task<IVmBackupSession> BeginBackupAsync(VmBackupRequest request, IOperationLog log, IArtifactLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.WithMemory)
        {
            throw new NotSupportedException("A snapshot with memory is not offered for Hyper-V VMs: back the VM up without memory.");
        }

        return await HyperVBackupSession.CreateAsync(this, request, log, ledger, cancellationToken).ConfigureAwait(false);
    }

    public Task<IVmRestoreSession> BeginRestoreAsync(VmRestorePlan plan, IOperationLog log, IArtifactLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return Task.FromResult<IVmRestoreSession>(new HyperVRestoreSession(this, plan, log, ledger));
    }

    /// <summary>
    /// After a crash: removes a backup's recovery checkpoint on whichever node has the VM now, or what an interrupted
    /// restore created (its VM, its disk files).
    /// </summary>
    public async Task CleanupArtifactAsync(ProviderArtifact artifact, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(log);
        if (artifact.Kind is HyperVArtifactKinds.RestoredVm or HyperVArtifactKinds.RestoredDisk)
        {
            var agent = Topology().Agents.FirstOrDefault(a => a.ProxyId.ToString("D") == artifact.NativeRef)
                ?? throw new InvalidOperationException($"The host agent ({artifact.NativeRef}) that holds {artifact.NativeId} is not connected; it is tried again later.");
            if (artifact.Kind == HyperVArtifactKinds.RestoredVm && artifact.NativeId is { Length: > 0 } vm)
            {
                await RunAsync(agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = vm, State = HyperVStates.Remove }, cancellationToken).ConfigureAwait(false);
                log.Info($"Removed the VM {NativeId(vm)} on {agent.Host.ComputerName} that an interrupted restore created (its disk files are removed with their own records).");
            }
            else if (artifact.Kind == HyperVArtifactKinds.RestoredDisk && artifact.NativeId is { Length: > 0 } file)
            {
                await RunAsync(agent, new HyperVCommand { Op = HyperVOps.DeleteFile, Path = file }, cancellationToken).ConfigureAwait(false);
                log.Info($"Deleted {file} on {agent.Host.ComputerName} that an interrupted restore created.");
            }

            return;
        }

        if (artifact.Kind is HyperVArtifactKinds.InstantVm or HyperVArtifactKinds.InstantDisks)
        {
            var agent = Topology().Agents.FirstOrDefault(a => a.ProxyId.ToString("D") == artifact.NativeRef)
                ?? throw new InvalidOperationException($"The host agent ({artifact.NativeRef}) that holds {artifact.NativeId} is not connected; it is tried again later.");
            if (artifact.Kind == HyperVArtifactKinds.InstantVm && artifact.NativeId is { Length: > 0 } vm)
            {
                // Its disks are the presentation's (pass-through), not files: removing the VM leaves nothing else.
                await RunAsync(agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = vm, State = HyperVStates.Remove }, cancellationToken).ConfigureAwait(false);
                log.Info($"Removed the VM {NativeId(vm)} on {agent.Host.ComputerName} that an interrupted instant recovery created.");
            }
            else if (artifact.Kind == HyperVArtifactKinds.InstantDisks && artifact.NativeId is { Length: > 0 } id)
            {
                await RunAsync(agent, new HyperVCommand { Op = HyperVOps.InstantRemove, Instant = new HyperVInstant(id) }, cancellationToken).ConfigureAwait(false);
                log.Info($"Ended the presentation of the instant disks {id} on {agent.Host.ComputerName} and deleted their overlays.");
            }

            return;
        }

        if (artifact.Kind == HyperVArtifactKinds.RollbackCheckpoint)
        {
            // Applying or removing it could undo a finished rollback or keep a half one: the administrator decides.
            if (artifact.NativeId is { Length: > 0 } safety)
            {
                log.Warning($"A quick rollback of VM {artifact.NativeRef} was interrupted; its safety checkpoint {safety} (\"{HyperVRestoreSession.SafetyCheckpointName}\") is still there. " +
                            "Apply it in Hyper-V Manager if the rollback did not finish, else delete it.");
            }

            return;
        }

        if (artifact.Kind == HyperVArtifactKinds.Checkpoint && artifact.NativeId is { Length: > 0 } snapshot)
        {
            foreach (var agent in Topology().Agents)
            {
                await RunAsync(agent, new HyperVCommand { Op = HyperVOps.DestroySnapshot, SnapshotId = snapshot }, cancellationToken).ConfigureAwait(false);
            }

            log.Info($"Removed the recovery checkpoint {snapshot} of VM {artifact.NativeRef} that an interrupted backup left behind.");
        }
    }

    /// <summary>
    /// The restore point was committed, but its checkpoint was not turned into a reference point yet: that is done now, on
    /// the node that has it.
    /// </summary>
    public async Task CommitArtifactAsync(ProviderArtifact artifact, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(log);
        if (artifact.Kind != HyperVArtifactKinds.Checkpoint || artifact.NativeId is not { Length: > 0 } snapshot)
        {
            return;
        }

        foreach (var agent in Topology().Agents)
        {
            var present = (await RunAsync(agent, new HyperVCommand { Op = HyperVOps.Artifacts }, cancellationToken).ConfigureAwait(false)).Artifacts ?? [];
            if (present.Any(a => a.Kind == HyperVArtifact.Snapshot && a.Id == snapshot))
            {
                var reference = (await RunAsync(agent, new HyperVCommand { Op = HyperVOps.ConvertToReferencePoint, SnapshotId = snapshot }, cancellationToken).ConfigureAwait(false)).ReferencePoint;
                log.Info($"The recovery checkpoint {snapshot} of VM {artifact.NativeRef} on {agent.Host.ComputerName} became the reference point {reference?.Id} for the next incremental backup.");
                return;
            }
        }
    }

    /// <summary>
    /// Removes the reference points of superseded restore points: the one each token names. Their ids stay usable for a
    /// quick rollback as long as the disk's change tracking history has them (spike H1).
    /// </summary>
    /// <remarks>
    /// A token without its reference point (written before the conversion: an older version, a conversion put off, a
    /// manifest read back) finds them by its RCT ids. A disk nobody wrote to keeps its RCT id over backups, so newer
    /// reference points of the VM may carry the same ids: the VM's newest reference point is never removed that way (it
    /// belongs to its newest restore point), nor one whose age the host does not tell.
    /// </remarks>
    public async Task ReleaseChangeTokensAsync(IEnumerable<ChangeToken> tokens, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(log);
        var values = tokens.Where(t => t.Kind == HyperVTokens.Kind).Select(t => HyperVTokens.Parse(t.Value)).OfType<HyperVTokens.ChangeTokenValue>().ToList();
        var named = values.Select(v => v.ReferencePointId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byRct = values.Where(v => v.ReferencePointId is null).Select(v => v.RctId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (named.Count == 0 && byRct.Count == 0)
        {
            return;
        }

        foreach (var agent in Topology().Agents)
        {
            var artifacts = (await RunAsync(agent, new HyperVCommand { Op = HyperVOps.Artifacts }, cancellationToken).ConfigureAwait(false)).Artifacts ?? [];
            var references = artifacts.Where(a => a.Kind == HyperVArtifact.ReferencePoint).ToList();
            foreach (var reference in references)
            {
                if (!named.Contains(reference.Id))
                {
                    if (!(reference.RctIds ?? []).Any(byRct.Contains))
                    {
                        continue;
                    }

                    var ages = references.Where(r => string.Equals(r.VmId, reference.VmId, StringComparison.OrdinalIgnoreCase)).Select(r => r.Created).ToList();
                    if (ages.Any(a => a is null) || ages.All(a => a <= reference.Created))
                    {
                        log.Info($"Kept the reference point {reference.Id} of VM {reference.VmId} on {agent.Host.ComputerName}: the released change token names only RCT ids, " +
                                 (ages.Any(a => a is null)
                                     ? "which it carries too, and the host does not tell the age of the VM's reference points."
                                     : "which it carries too, and it is the VM's newest reference point (its newest restore point's)."));
                        continue;
                    }
                }

                await RunAsync(agent, new HyperVCommand { Op = HyperVOps.DestroyReferencePoint, ReferencePointId = reference.Id }, cancellationToken).ConfigureAwait(false);
                log.Info($"Removed the reference point {reference.Id} of VM {reference.VmId} on {agent.Host.ComputerName}: a newer restore point took its place.");
            }
        }
    }

    /// <summary>Our checkpoints are found through the ledger, like vSphere's snapshots.</summary>
    public async IAsyncEnumerable<ProviderArtifact> FindTaggedArtifactsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A NIC's device name for restores: its name, numbered when several NICs share it (Hyper-V names them all "Network Adapter").</summary>
    internal static string NicDevice(IReadOnlyList<HyperVNic> nics, int index)
    {
        var name = string.IsNullOrWhiteSpace(nics[index].Name) ? "Network Adapter" : nics[index].Name;
        return nics.Count(n => string.Equals(n.Name, nics[index].Name, StringComparison.OrdinalIgnoreCase)) > 1 ? $"{name} #{index + 1}" : name;
    }

    /// <summary>VM ids and BIOS GUIDs as the other providers write them (lower case), so that guest agents match their VM.</summary>
    internal static string NativeId(string? guid) => Guid.TryParse(guid, out var parsed) ? parsed.ToString("D", CultureInfo.InvariantCulture) : guid ?? string.Empty;

    private static Dictionary<string, string> Properties(params (string Key, string? Value)[] values) =>
        values.Where(v => !string.IsNullOrEmpty(v.Value)).ToDictionary(v => v.Key, v => v.Value!, StringComparer.Ordinal);

    internal static string Json<T>(T value) => JsonSerializer.Serialize(value);
}
