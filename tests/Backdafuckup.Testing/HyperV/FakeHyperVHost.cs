using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Proxy.HyperV;
using Backdafuckup.Vhdx;

namespace Backdafuckup.Testing.HyperV;

/// <summary>
/// The failover cluster of fake hosts: VMs on its shared volume are seen by every node and owned by one
/// (<see cref="Move"/> is a live migration).
/// </summary>
public sealed class FakeHyperVCluster(string name, string folder)
{
    public string Name { get; } = name;

    public string SharedVolume { get; } = Path.Combine(folder, "ClusterStorage", "Volume1");

    internal List<FakeHyperVHost> Nodes { get; } = [];

    internal ConcurrentDictionary<string, FakeVm> Vms { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Moves the VM's role to <paramref name="node"/>; its disks, change tracking and reference points move with it.</summary>
    public void Move(string vmId, FakeHyperVHost node) => Vms[vmId].Owner = node;

    internal HyperVClusterFacts Facts() => new(Name, $"{Name}.lab.example", [.. Nodes.Select(n => n.ComputerName)],
        [new HyperVSharedVolume("Cluster Disk 1", SharedVolume, 64L << 30, 32L << 30)]);
}

/// <summary>
/// A Hyper-V host for tests: VMs with disks held in memory, guest writes, recovery checkpoints whose frozen disks are
/// real VHDX files (written by our writer, read by the agent's VHDX handles), RCT ids and change queries, reference
/// points and VMs defined from VHDX files. Records the operations it ran in <see cref="Calls"/>.
/// </summary>
public sealed class FakeHyperVHost : IHyperVHost
{
    private readonly string _folder;
    private readonly FakeHyperVCluster? _cluster;
    private readonly ConcurrentDictionary<string, FakeVm> _vms = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FakeSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public FakeHyperVHost(string computerName, string folder, FakeHyperVCluster? cluster = null)
    {
        ComputerName = computerName;
        _folder = folder;
        _cluster = cluster;
        cluster?.Nodes.Add(this);
        Directory.CreateDirectory(folder);
    }

    public string ComputerName { get; }

    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>VMs whose guest refuses an application-consistent checkpoint (no VSS integration service).</summary>
    public HashSet<string> NoVss { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A disk nobody wrote to since the last checkpoint keeps its RCT id, as on a real host (a VM that is off); false: the
    /// id moves on with each checkpoint.
    /// </summary>
    public bool KeepRctIdWithoutWrites { get; set; }

    /// <summary>
    /// How long a checkpoint, a change query and a conversion take; spent outside the host's lock, so that those of
    /// several VMs overlap as on a real host.
    /// </summary>
    public TimeSpan Latency { get; set; }

    /// <summary>The most checkpoints, change queries and conversions that were under way at once.</summary>
    public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

    private int _atOnce;
    private int _mostAtOnce;

    private async Task BusyAsync(CancellationToken cancellationToken)
    {
        var now = Interlocked.Increment(ref _atOnce);
        for (var most = Volatile.Read(ref _mostAtOnce); now > most; most = Volatile.Read(ref _mostAtOnce))
        {
            if (Interlocked.CompareExchange(ref _mostAtOnce, now, most) == most)
            {
                break;
            }
        }

        try
        {
            if (Latency > TimeSpan.Zero)
            {
                await Task.Delay(Latency, cancellationToken);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _atOnce);
        }
    }

    /// <summary>Thrown by the next operation of this kind (<see cref="HyperVOps"/>), once.</summary>
    public ConcurrentDictionary<string, Exception> FailNext { get; } = new(StringComparer.Ordinal);

    /// <summary>Operations whose next call does its work and then fails, as when the answer is lost on the way.</summary>
    public ConcurrentDictionary<string, Exception> FailAfterNext { get; } = new(StringComparer.Ordinal);

    /// <summary>The VMs this host can see: its own (not clustered), and in a cluster the clustered roles of every node.</summary>
    private IEnumerable<FakeVm> Visible => _cluster is null ? _vms.Values : _vms.Values.Concat(_cluster.Vms.Values);

    public FakeVm Vm(string idOrName) =>
        Visible.FirstOrDefault(v => string.Equals(v.Id, idOrName, StringComparison.OrdinalIgnoreCase) || v.Name == idOrName)
        ?? throw new InvalidOperationException($"No VM {idOrName} on {ComputerName}.");

    /// <summary>Adds a running Gen2 VM with empty disks of the given sizes (keys scsi0:0, scsi0:1, …).</summary>
    public FakeVm AddVm(string name, params long[] diskSizes)
    {
        var id = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var folder = Path.Combine(_cluster?.SharedVolume ?? _folder, name);
        Directory.CreateDirectory(folder);
        var vm = new FakeVm(id, name, folder) { Owner = this, BiosGuid = Guid.NewGuid().ToString("D").ToUpperInvariant() };
        for (var i = 0; i < diskSizes.Length; i++)
        {
            vm.Disks.Add(new FakeVmDisk($"scsi0:{i}", 0, i, diskSizes[i], Guid.NewGuid(), Path.Combine(folder, $"{name}-{i}.vhdx")));
        }

        vm.Nics.Add(new HyperVNic("Network Adapter", "00155D0A0B0C", "LAN", null, DeviceId: Guid.NewGuid().ToString("D")));
        if (_cluster is null)
        {
            _vms[id] = vm;
        }
        else
        {
            _cluster.Vms[id] = vm;
        }

        return vm;
    }

    /// <summary>The guest writes <paramref name="data"/> at <paramref name="offset"/> of a disk.</summary>
    public void Write(string vmId, string key, long offset, byte[] data)
    {
        lock (_gate)
        {
            Vm(vmId).Disk(key).Write(offset, data);
        }
    }

    /// <summary>The host's Windows version (Win32_OperatingSystem.Version); by default Windows Server 2025's.</summary>
    public string OsVersion { get; set; } = "10.0.26100";

    public Task<HyperVHostFacts> FactsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new HyperVHostFacts(ComputerName, $"{ComputerName.ToLowerInvariant()}.lab.example", OsVersion, _cluster?.Facts(),
            [new HyperVSharedVolume("D:", _folder, 128L << 30, 100L << 30)], ["LAN", "Isolated"]));

    public Task<IReadOnlyList<HyperVVm>> VmsAsync(string? vmId, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.Inventory);
        if (vmId is not null && !Guid.TryParse(vmId, out _))
        {
            // As Get-VM -Id does: a parameter binding error, which -ErrorAction does not turn into "not found".
            throw new InvalidOperationException($"Cannot bind parameter 'Id'. Cannot convert value \"{vmId}\" to type \"System.Guid\".");
        }

        lock (_gate)
        {
            // In a cluster a node reports the clustered VMs it owns, as Get-VM does.
            return Task.FromResult<IReadOnlyList<HyperVVm>>([.. Visible
                .Where(v => v.Owner == this && (vmId is null || string.Equals(v.Id, vmId, StringComparison.OrdinalIgnoreCase)))
                .Select(v => v.Describe(_cluster?.Vms.ContainsKey(v.Id) == true))]);
        }
    }

    public async Task<HyperVCheckpoint> CheckpointAsync(string vmId, int consistency, string name, CancellationToken cancellationToken)
    {
        await BusyAsync(cancellationToken);
        return await CheckpointNowAsync(vmId, consistency, name);
    }

    private Task<HyperVCheckpoint> CheckpointNowAsync(string vmId, int consistency, string name)
    {
        Fail(HyperVOps.Checkpoint);
        Calls.Enqueue($"checkpoint {vmId} {consistency}");
        lock (_gate)
        {
            var vm = Owned(vmId);
            string? warning = null;
            if (consistency == 1 && NoVss.Contains(vm.Id))
            {
                consistency = 2;
                warning = $"Production checkpoints cannot be created for '{vm.Name}': the guest's backup (VSS) integration service does not answer. The checkpoint is crash-consistent.";
            }

            var snapshotId = $"Microsoft:{Guid.NewGuid().ToString("D").ToUpperInvariant()}";
            var disks = new List<HyperVFrozenDisk>();
            foreach (var disk in vm.Disks)
            {
                // A real host's RCT id moves on only with writes (KeepRctIdWithoutWrites); the fake's by default with each checkpoint.
                if (!KeepRctIdWithoutWrites || disk.WrittenIn(disk.Generation))
                {
                    disk.Generation++;
                }

                var frozen = Path.Combine(vm.Folder, $"{Path.GetFileNameWithoutExtension(disk.Path)}_{disk.Generation:x8}.frozen.vhdx");
                for (var n = 2; File.Exists(frozen); n++)
                {
                    frozen = Path.Combine(vm.Folder, $"{Path.GetFileNameWithoutExtension(disk.Path)}_{disk.Generation:x8}-{n}.frozen.vhdx");
                }

                disk.WriteVhdx(frozen);
                disk.Frozen[frozen] = disk.Generation;
                disks.Add(new HyperVFrozenDisk(disk.Key, [frozen], disk.Size, disk.DiskId.ToString("D"), true, disk.RctId(disk.Generation)));
            }

            var configuration = vm.Configuration();
            _snapshots[snapshotId] = new FakeSnapshot(snapshotId, vm, name, disks, WriteGuestStateFiles(vm, snapshotId, configuration), configuration);
            return Task.FromResult(new HyperVCheckpoint(snapshotId, consistency, warning, disks));
        }
    }

    public async Task<HyperVChanges> QueryChangesAsync(string path, string rctId, long length, CancellationToken cancellationToken)
    {
        await BusyAsync(cancellationToken);
        return await QueryChangesNowAsync(path, rctId, length);
    }

    private Task<HyperVChanges> QueryChangesNowAsync(string path, string rctId, long length)
    {
        Fail(HyperVOps.QueryChanges);
        Calls.Enqueue($"query {Path.GetFileName(path)} since {rctId[^8..]}");
        lock (_gate)
        {
            var disk = Visible.SelectMany(v => v.Disks).FirstOrDefault(d => d.Frozen.ContainsKey(path))
                ?? throw new InvalidOperationException($"QueryChangesVirtualDisk({path}) failed: 5 (not the frozen file of a checkpoint)");
            var upTo = disk.Frozen[path];
            if (!disk.TryParse(rctId, out var since) || since < disk.ForgottenBefore || since > upTo)
            {
                return Task.FromResult(new HyperVChanges([], NoData: true));
            }

            return Task.FromResult(new HyperVChanges(disk.ChangesBetween(since, upTo), NoData: false));
        }
    }

    public async Task<HyperVReferencePoint> ConvertToReferencePointAsync(string snapshotId, CancellationToken cancellationToken)
    {
        await BusyAsync(cancellationToken);
        return await ConvertNowAsync(snapshotId);
    }

    private Task<HyperVReferencePoint> ConvertNowAsync(string snapshotId)
    {
        Fail(HyperVOps.ConvertToReferencePoint);
        Calls.Enqueue($"convert {snapshotId}");
        lock (_gate)
        {
            if (!_snapshots.TryRemove(snapshotId, out var snapshot))
            {
                throw new InvalidOperationException($"No checkpoint {snapshotId} on {ComputerName}.");
            }

            // An id of its own (not the checkpoint's), and its creation time.
            var reference = new FakeReferencePoint($"Microsoft:{Guid.NewGuid().ToString("D").ToUpperInvariant()}", snapshot.Name, [.. snapshot.Disks.Select(d => d.RctId!)], DateTimeOffset.UtcNow);
            snapshot.Vm.ReferencePoints[reference.Id] = reference;
            DropFrozen(snapshot);
            return Task.FromResult(new HyperVReferencePoint(reference.Id, reference.RctIds));
        }
    }

    public Task DestroySnapshotAsync(string snapshotId, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.DestroySnapshot);
        Calls.Enqueue($"destroy-snapshot {snapshotId}");
        lock (_gate)
        {
            if (_snapshots.TryRemove(snapshotId, out var snapshot))
            {
                DropFrozen(snapshot);
            }
        }

        return Task.CompletedTask;
    }

    public Task DestroyReferencePointAsync(string referencePointId, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.DestroyReferencePoint);
        Calls.Enqueue($"destroy-reference-point {referencePointId}");
        lock (_gate)
        {
            // A node knows the reference points of the VMs registered on it (they move with the VM).
            foreach (var vm in Visible.Where(v => v.Owner == this))
            {
                vm.ReferencePoints.TryRemove(referencePointId, out _);
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HyperVArtifact>> ArtifactsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<HyperVArtifact> artifacts =
            [
                .. _snapshots.Values.Select(s => new HyperVArtifact(HyperVArtifact.Snapshot, s.Id, s.Vm.Id, s.Name, null)),
                .. Visible.Where(v => v.Owner == this).SelectMany(v => v.ReferencePoints.Values.Select(r => new HyperVArtifact(HyperVArtifact.ReferencePoint, r.Id, v.Id, r.Name, r.Created, r.RctIds))),
            ];
            return Task.FromResult(artifacts);
        }
    }

    /// <summary>What define-vm warns about for a clustered VM (as Add-ClusterVirtualMachineRole does).</summary>
    public List<string> ClusterRoleWarnings { get; } = [];

    public Task<(string Id, IReadOnlyList<string> Warnings)> DefineVmAsync(HyperVVmDefinition definition, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.DefineVm);
        Calls.Enqueue($"define {definition.Name}");
        return CreateVmAsync(definition, HyperVOps.DefineVm, cancellationToken, null);
    }

    /// <summary>A VM as the definition says (define-vm), or one imported from a checkpoint's files that <paramref name="imported"/> fills in.</summary>
    private async Task<(string Id, IReadOnlyList<string> Warnings)> CreateVmAsync(
        HyperVVmDefinition definition, string op, CancellationToken cancellationToken, Action<FakeVm>? imported)
    {
        var id = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var vm = new FakeVm(id, definition.Name, definition.Path)
        {
            Owner = this,
            State = "off",
            Generation = definition.Generation,
            ProcessorCount = definition.ProcessorCount,
            MemoryBytes = definition.MemoryBytes,
            DynamicMemory = definition.DynamicMemory ? (definition.MemoryMinimumBytes ?? 512L << 20, definition.MemoryMaximumBytes ?? 1L << 40) : null,
            SecureBoot = definition.SecureBoot,
            Notes = definition.Notes,
            Defined = definition,
            BiosGuid = definition.BiosGuid?.ToUpperInvariant() ?? Guid.NewGuid().ToString("D").ToUpperInvariant(),
        };
        imported?.Invoke(vm);
        foreach (var d in definition.Disks)
        {
            if (d.DiskNumber is { } number)
            {
                // A pass-through disk: the instant disk the initiator presents with this number.
                var presented = _presented.Values.FirstOrDefault(x => x.Number == number) ?? throw new InvalidOperationException($"{ComputerName} has no disk {number}.");
                vm.Disks.Add(new FakeVmDisk(d.Key, d.Controller, d.Location, presented.Size, Guid.Empty, string.Empty) { PassThrough = presented });
                continue;
            }

            // The VM's disk holds what the restore wrote into its file.
            await using var chain = await VhdxChain.OpenFilesAsync(d.Path, cancellationToken).ConfigureAwait(false);
            var disk = new FakeVmDisk(d.Key, d.Controller, d.Location, chain.Capacity, chain.VirtualDiskId, d.Path);
            foreach (var extent in chain.AllocatedExtents)
            {
                var data = new byte[extent.Length];
                await chain.ReadAsync(extent.Offset, data, cancellationToken).ConfigureAwait(false);
                disk.Write(extent.Offset, data);
            }

            vm.Disks.Add(disk);
        }

        foreach (var n in definition.Nics)
        {
            // A new adapter gets a new device id, unless the definition gives the one the guest knows.
            vm.Nics.Add(new HyperVNic(n.Name, n.Mac ?? "00155D000000", definition.ConnectNics ? n.SwitchName : null, n.VlanId, DeviceId: n.DeviceId ?? Guid.NewGuid().ToString("D")));
        }

        // An instant recovery's VM keeps its configuration in its folder, as on a real host (its move takes it along).
        if (vm.Disks.Any(d => d.PassThrough is not null))
        {
            var configuration = ConfigurationFile(vm.Folder, id);
            Directory.CreateDirectory(Path.GetDirectoryName(configuration)!);
            await File.WriteAllTextAsync(configuration, vm.Name, cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (definition.Clustered && _cluster is not null)
            {
                _cluster.Vms[id] = vm;
            }
            else
            {
                _vms[id] = vm;
            }
        }

        if (FailAfterNext.TryRemove(op, out var lost))
        {
            throw lost;
        }

        return (id, definition.Clustered && _cluster is not null ? [.. ClusterRoleWarnings] : []);
    }

    public Task SetStateAsync(string vmId, string state, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.SetState);
        Calls.Enqueue($"{state} {vmId}");
        lock (_gate)
        {
            // Removing a VM that is gone already is fine, as on a real host.
            if (state is HyperVStates.Remove or HyperVStates.Delete && !Visible.Any(v => string.Equals(v.Id, vmId, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.CompletedTask;
            }

            var vm = Vm(vmId);
            switch (state)
            {
                case HyperVStates.Start:
                    if (vm.Tpm && !vm.Owner.Unwraps(vm.KeyProtector))
                    {
                        throw new InvalidOperationException($"'{vm.Name}' failed to start. {UnwrapRefusal}");
                    }

                    vm.State = "running";
                    vm.Starts++;
                    break;
                case HyperVStates.Shutdown or HyperVStates.TurnOff:
                    vm.State = "off";
                    break;
                case HyperVStates.Remove:
                    // Remove-VM deletes the configuration (the files of its disks stay).
                    _vms.TryRemove(vm.Id, out _);
                    _cluster?.Vms.TryRemove(vm.Id, out _);
                    DeleteConfiguration(vm);
                    break;
                case HyperVStates.Delete:
                    _vms.TryRemove(vm.Id, out _);
                    _cluster?.Vms.TryRemove(vm.Id, out _);
                    DeleteConfiguration(vm);
                    foreach (var disk in vm.Disks)
                    {
                        File.Delete(disk.Path);
                    }

                    break;
                default:
                    throw new InvalidOperationException($"unknown state {state}");
            }
        }

        return Task.CompletedTask;
    }

    public Task RenameVmAsync(string vmId, string name, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.Rename);
        Calls.Enqueue($"rename {vmId} {name}");
        lock (_gate)
        {
            Vm(vmId).Name = name;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// A standard checkpoint of a VM that is off: each disk's content goes into a frozen VHDX (change tracking can be asked
    /// on it) and the VM goes on with a copy of it, the file the rollback writes into. The disk's content follows that file
    /// when its change tracking is reset (the last step of a rollback); applying the checkpoint drops the copy.
    /// </summary>
    public Task<HyperVCheckpoint> SafetyCheckpointAsync(string vmId, string name, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.SafetyCheckpoint);
        Calls.Enqueue($"safety-checkpoint {vmId}");
        lock (_gate)
        {
            var vm = Owned(vmId);
            if (vm.State != "off")
            {
                throw new InvalidOperationException($"{vm.Name} is {vm.State}: the safety checkpoint is taken only when it is off.");
            }

            var snapshotId = Guid.NewGuid().ToString("D");
            var disks = new List<HyperVFrozenDisk>();
            foreach (var disk in vm.Disks)
            {
                disk.Generation++;
                var frozen = Path.Combine(vm.Folder, $"{Path.GetFileNameWithoutExtension(disk.Path)}_{disk.Generation:x8}.frozen.vhdx");
                disk.WriteVhdx(frozen);
                disk.Frozen[frozen] = disk.Generation;
                var current = Path.Combine(vm.Folder, $"{Path.GetFileNameWithoutExtension(disk.Path)}_{snapshotId}.avhdx");
                File.Copy(frozen, current);
                disk.Current = current;
                disks.Add(new HyperVFrozenDisk(disk.Key, [frozen], disk.Size, disk.DiskId.ToString("D"), false, null) { Current = current });
            }

            vm.Checkpoints[snapshotId] = name;
            // A standard checkpoint: its guest state files are of no interest here.
            _snapshots[snapshotId] = new FakeSnapshot(snapshotId, vm, name, disks, [], vm.Configuration());
            return Task.FromResult(new HyperVCheckpoint(snapshotId, 2, null, disks));
        }
    }

    public Task ApplyCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.ApplyCheckpoint);
        Calls.Enqueue($"apply-checkpoint {vmId}");
        lock (_gate)
        {
            var vm = Owned(vmId);
            if (!_snapshots.TryRemove(snapshotId, out var snapshot) || !vm.Checkpoints.TryRemove(snapshotId, out _))
            {
                throw new InvalidOperationException($"{vm.Name} has no checkpoint {snapshotId} (any more).");
            }

            // The disks keep the content they had at the checkpoint; what was written into the files after it is gone.
            vm.State = "off";
            foreach (var disk in vm.Disks)
            {
                DropCurrent(disk);
            }

            DropFrozen(snapshot);
        }

        return Task.CompletedTask;
    }

    public Task<bool> RemoveCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.RemoveCheckpoint);
        Calls.Enqueue($"remove-checkpoint {vmId}");
        lock (_gate)
        {
            var vm = Owned(vmId);
            if (_snapshots.TryRemove(snapshotId, out var snapshot) && vm.Checkpoints.TryRemove(snapshotId, out _))
            {
                foreach (var disk in vm.Disks)
                {
                    DropCurrent(disk);
                }

                DropFrozen(snapshot);
            }
        }

        return Task.FromResult(false);
    }

    /// <summary>New change tracking (ids from before are refused); the disk takes the content of its file after a safety checkpoint.</summary>
    public async Task ResetTrackingAsync(string vmId, string path, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.ResetTracking);
        Calls.Enqueue($"reset-tracking {Path.GetFileName(path)}");
        FakeVmDisk disk;
        lock (_gate)
        {
            var vm = Owned(vmId);
            if (vm.State != "off")
            {
                throw new InvalidOperationException($"{vm.Name} is {vm.State}; the change tracking of its disks is reset only while it is off.");
            }

            disk = vm.Disks.FirstOrDefault(d => d.Current == path || d.Path == path) ?? throw new InvalidOperationException($"{path} is not a disk file of {vm.Name}.");
        }

        await using var chain = await VhdxChain.OpenFilesAsync(path, cancellationToken).ConfigureAwait(false);
        var content = new byte[chain.Capacity];
        await chain.ReadAsync(0, content, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            disk.Replace(content);
            disk.ResetTracking();
        }
    }

    /// <summary>The iSCSI initiator's name: only its logins are accepted.</summary>
    public const string InitiatorName = "iqn.1991-05.com.microsoft:fake-hyperv-host";

    private readonly ConcurrentDictionary<string, FakePassThrough> _presented = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FakeInitiatorSession> _sessions = new(StringComparer.Ordinal);
    private int _nextDisk = 100;

    /// <summary>The disks the initiator presents now, by serial number.</summary>
    public IReadOnlyDictionary<string, FakePassThrough> Presented => _presented;

    public bool AuthorizeInstant(IPEndPoint initiator, string initiatorName, int port) => IPAddress.IsLoopback(initiator.Address) && initiatorName == InitiatorName;

    /// <summary>The initiator (the iSCSI client of the library) logs in, and each serial number's LUN becomes a disk of the host.</summary>
    public Task<IReadOnlyList<int>> AttachInstantAsync(int port, string targetName, IReadOnlyList<string> serials, CancellationToken cancellationToken)
    {
        Fail("instant-attach");
        Calls.Enqueue($"instant-attach {targetName}");
        lock (_gate)
        {
            var session = _sessions.GetOrAdd(targetName, _ => new FakeInitiatorSession(port, targetName));
            session.Ensure();
            var numbers = new List<int>();
            foreach (var serial in serials)
            {
                var lun = ushort.Parse(serial[(serial.LastIndexOf('-') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                if (!_presented.TryGetValue(serial, out var disk))
                {
                    disk = new FakePassThrough(session, lun, _nextDisk++, session.Capacity(lun));
                    _presented[serial] = disk;
                }

                numbers.Add(disk.Number);
            }

            return Task.FromResult<IReadOnlyList<int>>(numbers);
        }
    }

    public Task DetachInstantAsync(int port, string targetName, CancellationToken cancellationToken)
    {
        Fail("instant-detach");
        Calls.Enqueue($"instant-detach {targetName}");
        lock (_gate)
        {
            if (_sessions.TryRemove(targetName, out var session))
            {
                foreach (var (serial, _) in _presented.Where(p => p.Value.Session == session).ToList())
                {
                    _presented.TryRemove(serial, out _);
                }

                session.Dispose();
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>Where Hyper-V keeps a VM's configuration in its folder.</summary>
    public static string ConfigurationFile(string folder, string vmId) => Path.Combine(folder, "Virtual Machines", vmId + ".vmcx");

    /// <summary>Only an instant recovery's VM has a configuration file in the fake (see <see cref="DefineVmAsync"/>).</summary>
    private static void DeleteConfiguration(FakeVm vm)
    {
        var file = ConfigurationFile(vm.Folder, vm.Id);
        if (File.Exists(file))
        {
            File.Delete(file);
        }
    }

    /// <summary>The VM's pass-through disks become the VHDX files (their content is read from the files).</summary>
    public async Task<IReadOnlyList<string>> SwapToVhdxAsync(
        string vmId, IReadOnlyList<(int DiskNumber, string Path)> disks, bool clustered, string configurationFolder, CancellationToken cancellationToken)
    {
        Fail("instant-swap");
        Calls.Enqueue($"instant-swap {vmId}");
        var vm = Vm(vmId);
        if (vm.State != "off")
        {
            throw new InvalidOperationException($"{vm.Name} is {vm.State}; its disks are switched only while it is off.");
        }

        foreach (var (number, file) in disks)
        {
            var disk = vm.Disks.FirstOrDefault(d => d.PassThrough?.Number == number) ?? throw new InvalidOperationException($"{vm.Name} has no pass-through disk {number}.");
            await using var chain = await VhdxChain.OpenFilesAsync(file, cancellationToken).ConfigureAwait(false);
            var content = new byte[chain.Capacity];
            await chain.ReadAsync(0, content, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                disk.PassThrough = null;
                disk.Path = file;
                disk.Replace(content);
            }
        }

        // The configuration moves along (Move-VMStorage).
        if (!string.Equals(vm.Folder, configurationFolder, StringComparison.Ordinal))
        {
            var from = ConfigurationFile(vm.Folder, vm.Id);
            if (File.Exists(from))
            {
                var to = ConfigurationFile(configurationFolder, vm.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
                Directory.Delete(Path.GetDirectoryName(from)!);
            }

            vm.Folder = configurationFolder;
        }

        if (clustered && _cluster is not null)
        {
            lock (_gate)
            {
                _vms.TryRemove(vm.Id, out _);
                _cluster.Vms[vm.Id] = vm;
            }

            return [.. ClusterRoleWarnings];
        }

        return [];
    }

    private static void DropCurrent(FakeVmDisk disk)
    {
        if (disk.Current is { } current)
        {
            File.Delete(current);
            disk.Current = null;
        }
    }

    private FakeVm Owned(string vmId)
    {
        var vm = Vm(vmId);
        return vm.Owner == this ? vm : throw new InvalidOperationException($"'{vm.Name}' is owned by {vm.Owner.ComputerName}, not {ComputerName}.");
    }

    private static void DropFrozen(FakeSnapshot snapshot)
    {
        foreach (var disk in snapshot.Disks)
        {
            var vmDisk = snapshot.Vm.Disk(disk.Key);
            vmDisk.Frozen.Remove(disk.Chain[0]);
            File.Delete(disk.Chain[0]);
        }

        foreach (var file in snapshot.Files)
        {
            File.Delete(file);
        }

        var folder = Path.Combine(snapshot.Vm.Folder, "Snapshots");
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }

    /// <summary>
    /// What a recovery checkpoint keeps of the VM's guest state, as on a real host (spike H6): <c>Snapshots\&lt;id&gt;</c>
    /// .vmcx (here the VM's settings as JSON, with its vTPM's key protector and endorsement key), .vmgs (its guest state)
    /// and .vmrs.
    /// </summary>
    private static IReadOnlyList<string> WriteGuestStateFiles(FakeVm vm, string snapshotId, FakeVmConfiguration configuration)
    {
        var folder = Path.Combine(vm.Folder, "Snapshots");
        Directory.CreateDirectory(folder);
        var name = Path.Combine(folder, snapshotId["Microsoft:".Length..]);
        File.WriteAllBytes(name + ".vmcx", JsonSerializer.SerializeToUtf8Bytes(configuration));
        File.WriteAllBytes(name + ".vmgs", vm.GuestState);
        File.WriteAllBytes(name + ".vmrs", vm.RuntimeState);
        return [name + ".vmcx", name + ".vmgs", name + ".vmrs"];
    }

    /// <summary>The local guardian of this host: a vTPM whose key protector it wraps starts here.</summary>
    public string LocalGuardian => $"local guardian of {ComputerName}";

    /// <summary>
    /// The guardians whose key protectors this host unwraps: its own, and those whose certificates it was given (hosts that
    /// share the guardian of another).
    /// </summary>
    public HashSet<string> Guardians { get; } = new(StringComparer.Ordinal);

    private bool Unwraps(string? keyProtector) => keyProtector is not null && (keyProtector == LocalGuardian || Guardians.Contains(keyProtector));

    public Task<HyperVGuestState> GuestStateAsync(string snapshotId, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.GuestState);
        Calls.Enqueue($"guest-state {snapshotId}");
        lock (_gate)
        {
            var snapshot = _snapshots.TryGetValue(snapshotId, out var s) && s.Files.Count == 3 ? s : throw new InvalidOperationException($"No recovery checkpoint {snapshotId} on {ComputerName}.");
            return Task.FromResult(new HyperVGuestState(snapshot.Files[0], snapshot.Files[1], snapshot.Files[2], snapshot.Configuration.Tpm));
        }
    }

    public Task RestoreGuestStateAsync(string vmId, string stagedFile, bool newKeyProtector, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.RestoreGuestState);
        Calls.Enqueue($"restore-guest-state {vmId}{(newKeyProtector ? " new-key-protector" : string.Empty)}");
        var content = File.ReadAllBytes(stagedFile);
        lock (_gate)
        {
            var vm = Vm(vmId);
            if (vm.State != "off" || vm.Starts > 0 || vm.Generation != 2)
            {
                throw new InvalidOperationException($"{vm.Name} is {vm.State} (started {vm.Starts} times, generation {vm.Generation}); its guest state file is replaced only before its first start.");
            }

            vm.GuestState = content;
            if (newKeyProtector)
            {
                vm.KeyProtector = LocalGuardian;
                vm.Tpm = true;
                vm.EndorsementKey = Guid.NewGuid().ToString("N");
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>The message a host without the original's guardian gives when the VM starts (spike H6, G).</summary>
    public const string UnwrapRefusal = "The key protector could not be unwrapped. Details are included in the HostGuardianService-Client event log.";

    public async Task<HyperVImported> ImportVmAsync(string stagedConfiguration, HyperVVmDefinition definition, CancellationToken cancellationToken)
    {
        Fail(HyperVOps.ImportVm);
        var configuration = JsonSerializer.Deserialize<FakeVmConfiguration>(await File.ReadAllBytesAsync(stagedConfiguration, cancellationToken).ConfigureAwait(false))
                            ?? throw new InvalidDataException($"{stagedConfiguration} is empty.");
        var vmgs = Path.ChangeExtension(stagedConfiguration, ".vmgs");
        if (!File.Exists(vmgs) || !File.Exists(Path.ChangeExtension(stagedConfiguration, ".vmrs")))
        {
            throw new InvalidOperationException($"Compare-VM: the guest state or runtime state file of {stagedConfiguration} is missing.");
        }

        // The test start of a copy without disks: the key protector unwraps only where its guardian is. Another failure of it
        // (TestStartFailure) checks nothing: the VM is imported.
        if (TestStartFailure is null && configuration.Tpm && !Unwraps(configuration.KeyProtector))
        {
            Calls.Enqueue($"import-refused {definition.Name}");
            return new HyperVImported(null, [], $"'{configuration.Name} (key protector test)' failed to start. {UnwrapRefusal}");
        }

        Calls.Enqueue($"import {definition.Name}");
        var guestState = await File.ReadAllBytesAsync(vmgs, cancellationToken).ConfigureAwait(false);
        var (id, warnings) = await CreateVmAsync(definition, HyperVOps.ImportVm, cancellationToken, vm =>
        {
            vm.Imported = true;
            vm.GuestState = guestState;
            vm.Tpm = configuration.Tpm;
            vm.KeyProtector = configuration.KeyProtector;
            vm.EndorsementKey = configuration.EndorsementKey;
            vm.SecureBoot = definition.SecureBoot && configuration.SecureBoot;
        }).ConfigureAwait(false);
        return new HyperVImported(id, warnings, TestStartFailed: TestStartFailure);
    }

    /// <summary>The test start of an import fails for another reason than the key protector (e.g. too little memory).</summary>
    public string? TestStartFailure { get; set; }

    private void Fail(string op)
    {
        if (FailNext.TryRemove(op, out var ex))
        {
            throw ex;
        }
    }

    /// <param name="Files">Its guest state files: .vmcx, .vmgs, .vmrs.</param>
    private sealed record FakeSnapshot(string Id, FakeVm Vm, string Name, IReadOnlyList<HyperVFrozenDisk> Disks, IReadOnlyList<string> Files, FakeVmConfiguration Configuration);
}

/// <summary>A fake VM's configuration file (.vmcx) as JSON: what an import takes from it, the vTPM's key protector and endorsement key with it.</summary>
public sealed record FakeVmConfiguration(string Name, int Generation, int ProcessorCount, long MemoryBytes, bool SecureBoot, bool Tpm, string? KeyProtector, string? EndorsementKey);

/// <summary>A reference point of a fake VM; <paramref name="Created"/> null: a host that does not tell.</summary>
public sealed record FakeReferencePoint(string Id, string Name, IReadOnlyList<string> RctIds, DateTimeOffset? Created = null);

/// <summary>A VM of a fake host.</summary>
public sealed class FakeVm(string id, string name, string folder)
{
    public string Id { get; } = id;

    public string Name { get; set; } = name;

    /// <summary>Where its configuration is (the instant recovery's move takes it to the folder of its files).</summary>
    public string Folder { get; set; } = folder;

    public required FakeHyperVHost Owner { get; set; }

    public string State { get; set; } = "running";

    public int Generation { get; set; } = 2;

    public int ProcessorCount { get; set; } = 2;

    public long MemoryBytes { get; set; } = 2L << 30;

    /// <summary>Dynamic memory between these bounds; null: static memory.</summary>
    public (long Minimum, long Maximum)? DynamicMemory { get; set; }

    public bool SecureBoot { get; set; } = true;

    public string? BiosGuid { get; set; }

    public string? Notes { get; set; }

    /// <summary>What a define-vm or import-vm asked for (null for VMs added by the test).</summary>
    public HyperVVmDefinition? Defined { get; init; }

    /// <summary>Created by import-vm from a checkpoint's files (not by define-vm).</summary>
    public bool Imported { get; set; }

    /// <summary>How often it was started (a guest state file is replaced only before the first start).</summary>
    public int Starts { get; set; }

    /// <summary>Its guest state file (.vmgs: UEFI variables and the vTPM's contents); random for each VM, as two VMs' differ.</summary>
    public byte[] GuestState { get; set; } = RandomNumberGenerator.GetBytes(HyperVGuestStateFiles.PieceBytes + 4096);

    /// <summary>What a checkpoint keeps as its runtime state (.vmrs; small without memory).</summary>
    public byte[] RuntimeState { get; set; } = RandomNumberGenerator.GetBytes(4096);

    /// <summary>The VM has a vTPM, sealed by <see cref="KeyProtector"/>.</summary>
    public bool Tpm { get; set; }

    /// <summary>The guardian whose key protector seals the vTPM (<see cref="FakeHyperVHost.LocalGuardian"/> of the host that made it).</summary>
    public string? KeyProtector { get; set; }

    /// <summary>The vTPM's endorsement key: it stays only when its contents come back.</summary>
    public string? EndorsementKey { get; set; }

    /// <summary>Gives the VM a vTPM with a new key protector of its host.</summary>
    public void EnableTpm()
    {
        Tpm = true;
        KeyProtector = Owner.LocalGuardian;
        EndorsementKey = Guid.NewGuid().ToString("N");
    }

    /// <summary>What its configuration file (.vmcx) holds of it in the fake.</summary>
    public FakeVmConfiguration Configuration() => new(Name, Generation, ProcessorCount, MemoryBytes, SecureBoot, Tpm, KeyProtector, EndorsementKey);

    public List<FakeVmDisk> Disks { get; } = [];

    public List<HyperVNic> Nics { get; } = [];

    public ConcurrentDictionary<string, FakeReferencePoint> ReferencePoints { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Standard checkpoints (a rollback's safety checkpoint) by id → name.</summary>
    public ConcurrentDictionary<string, string> Checkpoints { get; } = new(StringComparer.OrdinalIgnoreCase);

    public FakeVmDisk Disk(string key) => Disks.First(d => d.Key == key);

    internal HyperVVm Describe(bool clustered) => new(
        Id, Name, State, Generation, "12.0", ProcessorCount, MemoryBytes, DynamicMemory is not null, SecureBoot, SecureBoot ? "1734C6E8-3154-4DDA-BA5F-A874CC483422" : null, BiosGuid, Folder,
        clustered, clustered ? Owner.ComputerName : null, !Owner.NoVss.Contains(Id),
        [.. Disks.Select(d => d.PassThrough is null
            ? new HyperVDisk(d.Key, "SCSI", d.Controller, d.Location, "vhdx", d.Path, d.Size, d.DiskId.ToString("D"))
            : new HyperVDisk(d.Key, "SCSI", d.Controller, d.Location, "passthrough", null, 0, null))], [.. Nics], Notes,
        DynamicMemory?.Minimum, DynamicMemory?.Maximum);
}

/// <summary>A disk of a fake VM: its content in 64 KiB chunks, and every write with the change-tracking generation it fell into.</summary>
public sealed class FakeVmDisk(string key, int controller, int location, long size, Guid diskId, string path)
{
    private const int Chunk = 64 * 1024;
    private readonly Dictionary<long, byte[]> _chunks = [];
    private readonly List<(long Generation, long Offset, long Length)> _writes = [];

    public string Key { get; } = key;

    public int Controller { get; } = controller;

    public int Location { get; } = location;

    public long Size { get; private set; } = size;

    public Guid DiskId { get; } = diskId;

    public string Path { get; set; } = path;

    /// <summary>A pass-through disk (instant recovery): reads and writes go to the initiator's LUN.</summary>
    public FakePassThrough? PassThrough { get; set; }

    /// <summary>The change-tracking generation: one more with each checkpoint. Writes fall into the current one.</summary>
    public long Generation { get; set; } = 1;

    /// <summary>Ids older than this have no change data any more (0xC03A0030).</summary>
    public long ForgottenBefore { get; set; }

    /// <summary>Frozen files of open checkpoints → the generation they froze.</summary>
    public Dictionary<string, long> Frozen { get; } = new(StringComparer.Ordinal);

    /// <summary>The GUID of the disk's change tracking; a new one after a reset, which refuses the ids from before.</summary>
    public Guid TrackingId { get; private set; } = diskId;

    /// <summary>The file the VM writes to under a safety checkpoint, or null.</summary>
    public string? Current { get; set; }

    public string RctId(long generation) => $"rctX:{TrackingId.ToString("D").Replace('-', ':')}:{generation:x8}";

    /// <summary>Change tracking turned off and on: a new GUID, and nothing known from before.</summary>
    public void ResetTracking()
    {
        TrackingId = Guid.NewGuid();
        ForgottenBefore = Generation;
    }

    /// <summary>The disk holds <paramref name="content"/> now (written past change tracking).</summary>
    public void Replace(byte[] content)
    {
        _chunks.Clear();
        for (long offset = 0; offset < content.LongLength; offset += Chunk)
        {
            var piece = content.AsSpan((int)offset, (int)Math.Min(Chunk, content.LongLength - offset));
            if (piece.ContainsAnyExcept((byte)0))
            {
                var chunk = new byte[Chunk];
                piece.CopyTo(chunk);
                _chunks[offset / Chunk] = chunk;
            }
        }
    }

    public bool TryParse(string rctId, out long generation)
    {
        generation = 0;
        var prefix = RctId(0)[..^8];
        return rctId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && long.TryParse(rctId[prefix.Length..], System.Globalization.NumberStyles.HexNumber, null, out generation);
    }

    public void Write(long offset, byte[] data)
    {
        if (PassThrough is { } lun)
        {
            lun.Write(offset, data);
            return;
        }

        for (var done = 0; done < data.Length;)
        {
            var at = offset + done;
            var index = at / Chunk;
            var within = (int)(at % Chunk);
            var n = Math.Min(Chunk - within, data.Length - done);
            if (!_chunks.TryGetValue(index, out var chunk))
            {
                _chunks[index] = chunk = new byte[Chunk];
            }

            Array.Copy(data, done, chunk, within, n);
            done += n;
        }

        _writes.Add((Generation, offset, data.Length));
    }

    /// <summary>Grows the disk (an online resize); the new area counts as changed.</summary>
    public void Grow(long newSize)
    {
        _writes.Add((Generation, Size, newSize - Size));
        Size = newSize;
    }

    /// <summary>The disk's content now.</summary>
    public byte[] Read(long offset, int length)
    {
        if (PassThrough is { } lun)
        {
            return lun.Read(offset, length);
        }

        var result = new byte[length];
        for (var done = 0; done < length;)
        {
            var at = offset + done;
            var within = (int)(at % Chunk);
            var n = Math.Min(Chunk - within, length - done);
            if (_chunks.TryGetValue(at / Chunk, out var chunk))
            {
                Array.Copy(chunk, within, result, done, n);
            }

            done += n;
        }

        return result;
    }

    /// <summary>Whether the guest wrote while the generation was the current one.</summary>
    internal bool WrittenIn(long generation) => _writes.Any(w => w.Generation == generation);

    internal IReadOnlyList<HyperVRange> ChangesBetween(long since, long upTo)
    {
        var ranges = _writes.Where(w => w.Generation >= since && w.Generation < upTo).Select(w => (Start: w.Offset, End: w.Offset + w.Length)).OrderBy(r => r.Start).ToList();
        var merged = new List<HyperVRange>();
        foreach (var (start, end) in ranges)
        {
            if (merged.Count > 0 && start <= merged[^1].Offset + merged[^1].Length)
            {
                var last = merged[^1];
                merged[^1] = last with { Length = Math.Max(last.Offset + last.Length, end) - last.Offset };
            }
            else
            {
                merged.Add(new HyperVRange(start, end - start));
            }
        }

        return merged;
    }

    /// <summary>Writes the content now into a new dynamic VHDX (a checkpoint's frozen file).</summary>
    internal void WriteVhdx(string file)
    {
        var writer = VhdxWriter.Create(FileVhdxTarget.Create(file), new VhdxCreateOptions(Size, DiskId));
        try
        {
            foreach (var (index, chunk) in _chunks.OrderBy(c => c.Key))
            {
                var offset = index * Chunk;
                if (offset < Size)
                {
                    writer.WriteAsync(offset, chunk.AsMemory(0, (int)Math.Min(Chunk, Size - offset)), CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
            }

            writer.CompleteAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

/// <summary>The fake host's iSCSI initiator logged in to one target (an instant recovery's): it logs in again when the connection broke (the agent restarted).</summary>
public sealed class FakeInitiatorSession(int port, string targetName) : IDisposable
{
    private readonly Lock _gate = new();
    private ISCSI.Client.ISCSIClient? _client;

    public int Port { get; } = port;

    /// <summary>How often the session was logged in (more than once after the target went away and came back).</summary>
    public int Logins { get; private set; }

    public void Ensure()
    {
        lock (_gate)
        {
            if (_client is { IsConnected: true })
            {
                return;
            }

            _client?.Disconnect();
            var client = new ISCSI.Client.ISCSIClient(FakeHyperVHost.InitiatorName);
            if (!client.Connect(IPAddress.Loopback, Port) || !client.Login(targetName))
            {
                client.Disconnect();
                throw new IOException($"The fake initiator could not log in to {targetName} on 127.0.0.1:{Port}.");
            }

            _client = client;
            Logins++;
        }
    }

    public long Capacity(ushort lun)
    {
        lock (_gate)
        {
            var size = _client!.ReadCapacity(lun, out var bytesPerSector);
            return (long)size;
        }
    }

    /// <summary>Runs an I/O; a broken connection is logged in again once (as the initiator recovers a session).</summary>
    public T Io<T>(Func<ISCSI.Client.ISCSIClient, T?> io, string what)
        where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            lock (_gate)
            {
                try
                {
                    if (_client is { IsConnected: true } client && io(client) is { } result)
                    {
                        return result;
                    }
                }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException or NullReferenceException)
                {
                    // Reconnect below.
                }
            }

            if (attempt >= 20)
            {
                throw new IOException($"{what} on 127.0.0.1:{Port} failed.");
            }

            Thread.Sleep(250);
            try
            {
                Ensure();
            }
            catch (IOException)
            {
                // The target is not back yet.
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_client is { } client)
            {
                if (client.IsConnected)
                {
                    client.Logout();
                }

                client.Disconnect();
                _client = null;
            }
        }
    }
}

/// <summary>A LUN of an instant recovery presented to the fake host as a disk (a pass-through disk for a VM).</summary>
public sealed class FakePassThrough(FakeInitiatorSession session, ushort lun, int number, long size)
{
    private const int SectorSize = 512;

    public FakeInitiatorSession Session { get; } = session;

    public ushort Lun { get; } = lun;

    public int Number { get; } = number;

    public long Size { get; } = size;

    public byte[] Read(long offset, int length)
    {
        var first = offset / SectorSize;
        var end = (offset + length + SectorSize - 1) / SectorSize;
        var data = Session.Io(c => c.Read(Lun, (ulong)first, (uint)(end - first), SectorSize), $"Reading {length} bytes at {offset} of LUN {Lun}");
        return data.AsSpan((int)(offset - first * SectorSize), length).ToArray();
    }

    public void Write(long offset, byte[] data)
    {
        var first = offset / SectorSize;
        var end = (offset + data.Length + SectorSize - 1) / SectorSize;
        var sectors = new byte[(end - first) * SectorSize];
        if (offset % SectorSize != 0 || data.Length % SectorSize != 0)
        {
            Read(first * SectorSize, sectors.Length).CopyTo(sectors, 0);
        }

        data.CopyTo(sectors, offset - first * SectorSize);
        Session.Io(c => c.Write(Lun, (ulong)first, sectors, SectorSize) ? sectors : null, $"Writing {data.Length} bytes at {offset} of LUN {Lun}");
    }
}
