using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.HyperV;

/// <summary>
/// The VM configuration stored with a Hyper-V restore point (<see cref="HyperVArtifactKinds.MetadataFormat"/>): the VM as
/// its host reported it at the backup, and where it ran.
/// </summary>
/// <param name="FirmwareState">
/// The VM's guest state file (<see cref="VmFirmwareKinds.HyperVVmgs"/>: UEFI variables and vTPM); null in restore points
/// from before it was saved, and when it could not be read.
/// </param>
public sealed record HyperVVmConfig(HyperVVm Vm, string Host, string? Cluster, VmFirmwareState? FirmwareState = null);

/// <summary>
/// One backup of a Hyper-V VM (spec 2026-12-13-2014, C): a recovery checkpoint on the node that owns the VM, its frozen
/// VHDX files read there by the host agent, RCT for the changes since the last backup, and the checkpoint turned into a
/// reference point once the restore point is committed.
/// </summary>
internal sealed class HyperVBackupSession : IVmBackupSession
{
    private readonly HyperVHypervisorSession _owner;
    private readonly HyperVHostAgent _agent;
    private readonly IArtifactLedger _ledger;
    private readonly IOperationLog _log;
    private readonly HyperVCheckpoint _checkpoint;
    private readonly Guid _artifact;
    private readonly Dictionary<string, HyperVFrozenDisk> _frozen;
    private readonly List<HostFileReader> _readers = [];
    private bool _finished;

    /// <summary>The reference point the checkpoint became (<see cref="CommitAsync"/>); null before.</summary>
    private string? _referencePoint;

    private HyperVBackupSession(
        HyperVHypervisorSession owner, HyperVHostAgent agent, IArtifactLedger ledger, IOperationLog log, HyperVCheckpoint checkpoint, Guid artifact, VmDescriptor vm,
        IReadOnlyList<SnapshotDisk> disks, IReadOnlyList<SnapshotDisk> excluded, VmMetadataBlob metadata, GuestFreezeResult? freeze, SnapshotFacts facts, bool warned)
    {
        _owner = owner;
        _agent = agent;
        _ledger = ledger;
        _log = log;
        _checkpoint = checkpoint;
        _artifact = artifact;
        _frozen = checkpoint.Disks.ToDictionary(d => d.Key, StringComparer.Ordinal);
        Vm = vm;
        Disks = disks;
        ExcludedDisks = excluded;
        Metadata = metadata;
        GuestFreeze = freeze;
        Snapshot = facts;
        Warned = warned;
    }

    public VmDescriptor Vm { get; }

    public IReadOnlyList<SnapshotDisk> Disks { get; }

    public IReadOnlyList<SnapshotDisk> ExcludedDisks { get; }

    public VmMetadataBlob Metadata { get; }

    public string SnapshotId => _checkpoint.SnapshotId;

    public GuestFreezeResult? GuestFreeze { get; }

    public SnapshotFacts? Snapshot { get; }

    public bool Warned { get; }

    public TimeSpan? ReleaseDuration { get; private set; }

    public static async Task<HyperVBackupSession> CreateAsync(HyperVHypervisorSession owner, VmBackupRequest request, IOperationLog log, IArtifactLedger ledger, CancellationToken cancellationToken)
    {
        var found = await owner.FindVmAsync(request.VmId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"VM {request.VmId} is registered on no host of {owner.Address} ({string.Join(", ", owner.Topology().Agents.Select(a => a.Host.ComputerName))}).");
        var (agent, vm) = found;
        var host = agent.Host.ComputerName;

        // Only VHDX and VHD files are in a checkpoint; pass-through disks are not.
        var files = vm.Disks.Where(d => d.Kind is "vhdx" or "vhd").OrderBy(d => d.Key, StringComparer.Ordinal).ToList();
        var bootKey = files.FirstOrDefault()?.Key;
        var candidates = files.Select(d => new VmDiskCandidate(d.Key, HyperVHypervisorSession.NativeId(d.DiskId), FileName(d.Path), d.VirtualSize, d.Key == bootKey)).ToList();
        var choice = VmDiskSelection.Choose(request.Disks, candidates, vm.Name);
        foreach (var note in choice.Notes)
        {
            log.Info(note);
        }

        foreach (var warning in choice.Warnings)
        {
            log.Warning(warning);
        }

        if (choice.NothingLeft)
        {
            throw new InvalidOperationException($"The job leaves out every disk of {vm.Name} ({string.Join(", ", candidates.Select(d => d.Name))}): back up at least one of them, or take the VM out of the job.");
        }

        var excluded = new List<SnapshotDisk>();
        foreach (var disk in vm.Disks.Where(d => d.Kind == "passthrough"))
        {
            log.Warning($"{vm.Name}: the pass-through disk {disk.Key} is not backed up (Hyper-V checkpoints leave pass-through disks out); a restore leaves it out.");
        }

        foreach (var disk in files.Where(d => choice.Excluded.Contains(d.Key)))
        {
            var (storageId, storageName) = Storage(disk.Path, agent.Host);
            excluded.Add(new SnapshotDisk(disk.Key, HyperVHypervisorSession.NativeId(disk.DiskId), string.Empty, FileName(disk.Path), disk.VirtualSize, disk.Key == bootKey,
                storageId, storageName, new Dictionary<string, string>()) { Exclusion = DiskExclusions.Job });
            log.Info($"{FileName(disk.Path)} ({disk.Key}) is not backed up: the job leaves it out. It is in the VM's checkpoint all the same, but not read; a restore creates it empty.");
        }

        if (files.Count == 0)
        {
            throw new InvalidOperationException($"VM {vm.Name} has no VHDX disk that can be backed up (pass-through disks are left out by Hyper-V checkpoints).");
        }

        // Our agent in the guest freezes it itself: the checkpoint is then crash-consistent by itself (two VSS runs in one guest
        // would collide). Without our agent, Hyper-V's backup integration service runs VSS in the guest, as VMware Tools do.
        var platformQuiesce = request.Quiescer is null && request.PlatformQuiesce;
        var level = platformQuiesce ? 1 : 2;
        var name = $"{HyperVArtifactKinds.CheckpointPrefix} {request.RestorePointId:D}";
        var artifact = await ledger.RecordAsync(HyperVArtifactKinds.Checkpoint, string.Empty, vm.Id,
            HyperVHypervisorSession.Json(new { host, vm = vm.Name, session = request.SessionId, job = request.JobId, restorePoint = request.RestorePointId }), cancellationToken).ConfigureAwait(false);
        request.Quiescer?.LeaveOutDisks([.. excluded.Select(d => d.SourceDiskId).Where(id => id.Length > 0)]);
        var (freeze, freezeResult) = await GuestFreezeOrchestration.FreezeAsync(request.Quiescer, log, cancellationToken).ConfigureAwait(false);
        HyperVCheckpoint? checkpoint = null;
        var watch = Stopwatch.StartNew();
        try
        {
            checkpoint = (await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.Checkpoint, VmId = vm.Id, Consistency = level, Name = name }, cancellationToken,
                owner.Options.CheckpointTimeout).ConfigureAwait(false)).Checkpoint ?? throw new InvalidDataException($"The host agent on {host} took no checkpoint of {vm.Name}.");
        }
        finally
        {
            watch.Stop();
            freezeResult = await GuestFreezeOrchestration.ThawAsync(freeze, freezeResult, snapshotTaken: checkpoint is not null).ConfigureAwait(false);
            if (checkpoint is null)
            {
                await ledger.UpdateAsync(artifact, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
            }
        }

        await ledger.UpdateAsync(artifact, ArtifactState.Active, checkpoint.SnapshotId, cancellationToken).ConfigureAwait(false);
        var seconds = watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture);
        var warned = false;
        if (freezeResult is not null)
        {
            GuestFreezeOrchestration.Report(log, freezeResult, watch.Elapsed);
        }
        else if (platformQuiesce && vm.State == "off")
        {
            // Hyper-V takes a "production" checkpoint of a VM that is off without asking a guest: its disks are at rest.
            freezeResult = new GuestFreezeResult(true, "powered off (its disks are at rest)", TimeSpan.Zero, watch.Elapsed, []);
            log.Info($"{vm.Name} is powered off: its recovery checkpoint ({seconds} s) holds the disks at rest, there is no guest to quiesce.");
        }
        else if (platformQuiesce && checkpoint.Consistency == 1)
        {
            freezeResult = new GuestFreezeResult(true, "quiesced by the Hyper-V backup integration service (VSS in the guest)", TimeSpan.Zero, watch.Elapsed, []);
            log.Info($"{vm.Name}: recovery checkpoint quiesced by the Hyper-V backup integration service (VSS in the guest) in {seconds} s.");
        }
        else if (platformQuiesce)
        {
            freezeResult = GuestFreezeResult.NotConsistent($"Hyper-V could not quiesce the checkpoint: {checkpoint.Warning}");
            log.Warning($"{vm.Name}: Hyper-V could not quiesce the checkpoint ({checkpoint.Warning}); it was taken crash-consistent. " +
                        "Turn on the guest's backup (volume shadow copy) integration service, or install our agent in the guest.");
            warned = true;
        }

        try
        {
            var disks = new List<SnapshotDisk>();
            foreach (var frozen in checkpoint.Disks.Where(d => !choice.Excluded.Contains(d.Key)).OrderBy(d => d.Key, StringComparer.Ordinal))
            {
                var path = frozen.Chain[0];
                var (storageId, storageName) = Storage(path, agent.Host);
                disks.Add(new SnapshotDisk(frozen.Key, HyperVHypervisorSession.NativeId(frozen.DiskId), path, FileName(path), frozen.VirtualSize, frozen.Key == bootKey,
                    storageId, storageName, new Dictionary<string, string>
                    {
                        ["path"] = path,
                        ["chain"] = string.Join('|', frozen.Chain),
                        ["host"] = host,
                        ["rctId"] = frozen.RctId ?? string.Empty,
                    }));
            }

            var missing = files.Where(f => !choice.Excluded.Contains(f.Key) && disks.All(d => d.Key != f.Key)).ToList();
            if (missing.Count > 0)
            {
                throw new InvalidOperationException($"The checkpoint of {vm.Name} on {host} has no frozen file for {string.Join(", ", missing.Select(m => $"{m.Key} ({m.Path})"))}.");
            }

            var stores = disks.Select(d => d.StorageName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var untracked = checkpoint.Disks.Where(d => !choice.Excluded.Contains(d.Key) && d is { Tracking: false } or { RctId: null }).Select(d => FileName(d.Chain[0])).ToList();
            log.Info($"Recovery checkpoint of {vm.Name} on {host} created in {seconds} s: {disks.Count} disk(s) in {string.Join(", ", stores)}" +
                     (untracked.Count > 0 ? $"; change tracking (RCT) is off for {string.Join(", ", untracked)}, which are read in full." : "."));
            var (firmware, firmwareWarned) = await CaptureFirmwareAsync(owner, agent, vm, checkpoint.SnapshotId, log, cancellationToken).ConfigureAwait(false);
            warned |= firmwareWarned;
            var metadata = new VmMetadataBlob(HyperVArtifactKinds.MetadataFormat, JsonSerializer.SerializeToUtf8Bytes(new HyperVVmConfig(vm, host, agent.Host.Cluster?.Name, firmware)));
            var descriptor = new VmDescriptor
            {
                VmId = HyperVHypervisorSession.NativeId(vm.Id),
                Name = vm.Name,
                Description = string.IsNullOrEmpty(vm.Notes) ? null : vm.Notes,
                VCpus = vm.ProcessorCount,
                MemoryBytes = vm.MemoryBytes,
                Firmware = vm.Generation == 2 ? "uefi" : "bios",
                SecureBoot = vm.SecureBoot,
                HasVtpm = firmware?.HasVtpm ?? false,
                FirmwareState = firmware?.Summary(),
                Nics = [.. vm.Nics.Select((n, i) => new VmNic(HyperVHypervisorSession.NicDevice(vm.Nics, i), n.Mac, n.SwitchName ?? string.Empty, n.SwitchName ?? string.Empty, 1500))],
            };
            var facts = new SnapshotFacts(watch.Elapsed, TimeSpan.Zero, disks.Count, stores, null) { DisksAtOnce = true };
            return new HyperVBackupSession(owner, agent, ledger, log, checkpoint, artifact, descriptor, disks, excluded, metadata, freezeResult, facts, warned);
        }
        catch
        {
            await DestroyQuietlyAsync(owner, agent, checkpoint.SnapshotId, vm.Name, log).ConfigureAwait(false);
            await ledger.UpdateAsync(artifact, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ChangedExtents> GetChangedExtentsAsync(SnapshotDisk disk, ChangeToken? since, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var frozen = _frozen[disk.Key];
        if (!frozen.Tracking || frozen.RctId is null)
        {
            return ChangedExtents.FullAllocated($"resilient change tracking (RCT) is off for {disk.Name} (VM configuration version below 6.2?)",
                await AllocatedAsync(frozen, cancellationToken).ConfigureAwait(false), FullReadReasons.NoChangeData);
        }

        if (since is null || since.Kind != HyperVTokens.Kind)
        {
            return ChangedExtents.FullAllocated("first backup with resilient change tracking", await AllocatedAsync(frozen, cancellationToken).ConfigureAwait(false), FullReadReasons.FirstBackup);
        }

        if (HyperVTokens.Parse(since.Value) is not { } last)
        {
            return ChangedExtents.FullAllocated($"the last backup's change token ({since.Value}) is not one of Hyper-V's", await AllocatedAsync(frozen, cancellationToken).ConfigureAwait(false));
        }

        if (last.Size != frozen.VirtualSize)
        {
            return ChangedExtents.FullAllocated($"{disk.Name} changed its size since the last backup ({Size(last.Size)} → {Size(frozen.VirtualSize)})",
                await AllocatedAsync(frozen, cancellationToken).ConfigureAwait(false), FullReadReasons.SizeChanged);
        }

        if (!string.Equals(HyperVTokens.Epoch(last.RctId), HyperVTokens.Epoch(frozen.RctId), StringComparison.OrdinalIgnoreCase))
        {
            return ChangedExtents.FullAllocated($"the change tracking of {disk.Name} started over since the last backup (another RCT file)",
                await AllocatedAsync(frozen, cancellationToken).ConfigureAwait(false), FullReadReasons.CbtReenabled);
        }

        var changes = (await _owner.RunAsync(_agent, new HyperVCommand { Op = HyperVOps.QueryChanges, Path = frozen.Chain[0], RctId = last.RctId, Length = frozen.VirtualSize },
            cancellationToken).ConfigureAwait(false)).Changes ?? throw new InvalidDataException($"The host agent on {_agent.Host.ComputerName} answered no changes for {disk.Name}.");
        if (changes.NoData)
        {
            return ChangedExtents.FullAllocated($"Hyper-V has no change tracking data for {disk.Name} since the last backup any more (RCT id {last.RctId})",
                await AllocatedAsync(frozen, cancellationToken).ConfigureAwait(false), FullReadReasons.ChangeDataGone);
        }

        return new ChangedExtents(false, null, [.. changes.Ranges.Where(r => r.Length > 0).Select(r => new DiskExtent(r.Offset, r.Length))]);
    }

    public async Task<IDiskSource> OpenReaderAsync(SnapshotDisk disk, DiskReaderOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(options);
        var frozen = _frozen[disk.Key];
        var host = _agent.Host.ComputerName;
        var parents = frozen.Chain.Count > 1 ? $" with its {frozen.Chain.Count - 1} parent file(s)" : string.Empty;
        var (connections, inFlight) = (Math.Clamp(options.Connections, 1, 16), Math.Max(1, options.MaxInFlightPerConnection));

        // The repository on a proxy (spec 2026-12-13-2014, C): the host agent reads the files itself, into the repository it
        // holds or through the data port of the proxy that holds it. Nothing is opened here unless the server has to read after all.
        if (options.DirectProxyId is { } holder)
        {
            if (_agent.Can(ProxyCapabilities.HyperVVhdx))
            {
                _log.Info($"{disk.Name} of {Vm.Name}: {frozen.Chain[0]}{parents} is read on {host} by its host agent (proxy {_agent.ProxyName}) itself, " +
                          (holder == _agent.ProxyId ? "into the repository it holds." : "for the repository on another proxy."));
                return Track(new HostFileReader(this, frozen, connections, inFlight, new DirectDiskSource
                {
                    Kind = DirectSourceKinds.HyperVVhdx,
                    Path = frozen.Chain[0],
                    Chain = frozen.Chain,
                    DiskId = Guid.TryParse(frozen.DiskId, out var diskId) ? diskId : null,
                    Where = $"host {host}",
                }));
            }

            _log.Info($"{disk.Name} of {Vm.Name}: the host agent on {host} (proxy {_agent.ProxyName}) cannot read its VHDX files into a repository itself " +
                      $"(its agent does not offer {ProxyCapabilities.HyperVVhdx}; an older version?): this server reads {frozen.Chain[0]}{parents} through it, " +
                      "and its data passes this server.");
            return new ThroughServer(await OpenNowAsync(new HostFileReader(this, frozen, connections, inFlight, null), cancellationToken).ConfigureAwait(false));
        }

        var reader = await OpenNowAsync(new HostFileReader(this, frozen, connections, inFlight, null), cancellationToken).ConfigureAwait(false);
        _log.Info($"{disk.Name} of {Vm.Name}: reading {reader.Description}{parents}.");
        return reader;
    }

    private HostFileReader Track(HostFileReader reader)
    {
        lock (_readers)
        {
            _readers.Add(reader);
        }

        return reader;
    }

    /// <summary>The file opened on the host and read through the agent's tunnel from now on.</summary>
    private async Task<HostFileReader> OpenNowAsync(HostFileReader reader, CancellationToken cancellationToken)
    {
        Track(reader);
        try
        {
            await reader.OpenHereAsync(cancellationToken).ConfigureAwait(false);
            return reader;
        }
        catch
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The disk's RCT id and size; once <see cref="CommitAsync"/> turned the checkpoint into a reference point, also that
    /// reference point (the engine asks again after the commit), so that releasing the token removes only it.
    /// </summary>
    public ChangeToken? GetNewChangeToken(SnapshotDisk disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        return _frozen[disk.Key] is { Tracking: true, RctId: { } rct } frozen
            ? new ChangeToken(HyperVTokens.Kind, HyperVTokens.Format(rct, frozen.VirtualSize, Volatile.Read(ref _referencePoint)))
            : null;
    }

    /// <summary>The restore point is committed: the checkpoint becomes the reference point the next backup asks RCT from.</summary>
    public async Task CommitAsync(IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        await CloseReadersAsync().ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        HyperVReferencePoint reference;
        try
        {
            reference = (await _owner.RunAsync(_agent, new HyperVCommand { Op = HyperVOps.ConvertToReferencePoint, SnapshotId = _checkpoint.SnapshotId }, cancellationToken)
                .ConfigureAwait(false)).ReferencePoint ?? throw new InvalidDataException($"The host agent on {_agent.Host.ComputerName} made no reference point.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _ledger.UpdateAsync(_artifact, ArtifactState.CommitPending, _checkpoint.SnapshotId, CancellationToken.None).ConfigureAwait(false);
            _finished = true;
            throw new SnapshotCleanupDeferredException(
                $"The recovery checkpoint of {Vm.Name} on {_agent.Host.ComputerName} could not be turned into a reference point yet ({ex.Message}); this is tried again later.", ex);
        }

        _finished = true;
        Volatile.Write(ref _referencePoint, reference.Id);
        ReleaseDuration = watch.Elapsed;
        await _ledger.UpdateAsync(_artifact, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
        var lost = _frozen.Values.Where(d => d.RctId is { } id && !reference.RctIds.Contains(id, StringComparer.OrdinalIgnoreCase)).Select(d => d.Key).ToList();
        log.Info($"Recovery checkpoint of {Vm.Name} turned into reference point {reference.Id} in {watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture)} s " +
                 "(Hyper-V merges the checkpoint's files in the background).");
        if (lost.Count > 0)
        {
            log.Warning($"The reference point of {Vm.Name} does not carry the RCT ids of {string.Join(", ", lost)}; their next backup may read them in full.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseReadersAsync().ConfigureAwait(false);
        if (!_finished)
        {
            _finished = true;
            await DestroyQuietlyAsync(_owner, _agent, _checkpoint.SnapshotId, Vm.Name, _log).ConfigureAwait(false);
            await _ledger.UpdateAsync(_artifact, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<DiskExtent>> AllocatedAsync(HyperVFrozenDisk frozen, CancellationToken cancellationToken)
    {
        var allocated = (await _owner.RunAsync(_agent, new HyperVCommand { Op = HyperVOps.Allocated, Path = frozen.Chain[0] }, cancellationToken).ConfigureAwait(false)).Changes;
        return [.. (allocated?.Ranges ?? []).Select(r => new DiskExtent(r.Offset, r.Length))];
    }

    private async Task CloseReadersAsync()
    {
        List<HostFileReader> open;
        lock (_readers)
        {
            open = [.. _readers];
        }

        foreach (var reader in open)
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task DestroyQuietlyAsync(HyperVHypervisorSession owner, HyperVHostAgent agent, string snapshotId, string vmName, IOperationLog log)
    {
        try
        {
            await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.DestroySnapshot, SnapshotId = snapshotId }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            log.Warning($"The recovery checkpoint {snapshotId} of {vmName} on {agent.Host.ComputerName} could not be removed ({ex.Message}); it is removed when the server cleans up.");
        }
    }

    /// <summary>
    /// The VM's guest state from the files of its recovery checkpoint (spec 2026-12-14-1553, D): the UEFI variables (Secure
    /// Boot keys, boot entries) and the vTPM, with the configuration a restore imports to keep the vTPM. Generation 1 VMs
    /// have no UEFI variables. A read that fails is a warning (<c>true</c>), never a failed backup.
    /// </summary>
    private static async Task<(VmFirmwareState? State, bool Warned)> CaptureFirmwareAsync(
        HyperVHypervisorSession owner, HyperVHostAgent agent, HyperVVm vm, string snapshotId, IOperationLog log, CancellationToken cancellationToken)
    {
        var host = agent.Host.ComputerName;
        if (vm.Generation != 2)
        {
            return (null, false);
        }

        if (!agent.Can(ProxyCapabilities.HyperVGuestState))
        {
            log.Info($"The host agent on {host} cannot read guest state files (it does not offer {ProxyCapabilities.HyperVGuestState}; an older version?), " +
                     $"so the UEFI variables of {vm.Name} are not saved; a restore creates the VM with fresh ones. The agent updates itself from this server.");
            return (null, false);
        }

        try
        {
            var state = await HyperVGuestStateTransfer.CaptureAsync(owner, agent, snapshotId, cancellationToken).ConfigureAwait(false);
            var companions = (state.Files ?? new Dictionary<string, byte[]>()).Select(f => $"{f.Key} ({HyperVGuestStateTransfer.Size(f.Value.LongLength)})").ToList();
            log.Info($"UEFI variables (Secure Boot keys, boot entries){(state.HasVtpm ? " and vTPM" : string.Empty)} of {vm.Name} saved from its recovery checkpoint on {host}: " +
                     $"its guest state file {state.ContentName} ({HyperVGuestStateTransfer.Size(state.Content.LongLength)})" +
                     (companions.Count > 0 ? $", with its configuration and runtime state {string.Join(", ", companions)}." : "."));
            return (state, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            log.Warning($"The UEFI variables (Secure Boot keys, boot entries) and vTPM of {vm.Name} could not be read from its recovery checkpoint on {host}: {ex.Message} " +
                        "The disks are backed up all the same; a restore of this restore point creates the VM with fresh UEFI variables and without the vTPM's contents.");
            return (null, true);
        }
    }

    private static string FileName(string? path) => path is null ? string.Empty : path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    /// <summary>The storage of a disk file (its CSV, or the host's volume), else the file's folder.</summary>
    private static (string Id, string Name) Storage(string? path, HyperVHostFacts host)
    {
        if (path is null)
        {
            return (string.Empty, string.Empty);
        }

        var folder = path[..Math.Max(0, path.LastIndexOfAny(['\\', '/']))];
        return HyperVStorage.Of(path, host) ?? (folder, folder);
    }

    private static string Size(long bytes) =>
        bytes >= 1L << 30
            ? (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.CurrentCulture) + " GiB"
            : (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.CurrentCulture) + " MiB";

    /// <summary>
    /// The frozen VHDX of one disk on its host. Read through the server: opened on the host and read through the agent's
    /// tunnel. Read by the host agent itself (<see cref="Direct"/>: a repository on a proxy): nothing is open on the host
    /// until the server has to read it after all (<see cref="OpenHereAsync"/>). Closing it closes the file on the host.
    /// </summary>
    private sealed class HostFileReader(HyperVBackupSession session, HyperVFrozenDisk frozen, int connections, int inFlight, DirectDiskSource? direct)
        : IDiskReader, IProxyDiskSource
    {
        private readonly SemaphoreSlim _opening = new(1, 1);
        private IProxyDisk? _file;
        private IDiskReader? _inner;
        private int _closed;

        public long Capacity => frozen.VirtualSize;

        /// <summary>"vhdx": the frozen file read by the host agent on its host (local there, like a HotAdd disk on its proxy).</summary>
        public string TransportName => HyperVArtifactKinds.Transport;

        /// <summary>The host agent that reads it itself, or where the file is open for the server.</summary>
        public ProxyDiskLocation? Location => direct is not null ? new ProxyDiskLocation(session._agent.ProxyId, session._agent.ProxyName, string.Empty) : _file?.Location;

        public DirectDiskSource? Direct => direct;

        /// <summary>"proxy hv01 (host hv01.example.local) C:\ClusterStorage\Volume1\app01\app01.vhdx" once open, for messages.</summary>
        public string Description => _file?.Description ?? $"{frozen.Chain[0]} on {session._agent.Host.ComputerName}";

        public int MaxRequestBytes => Opened().MaxRequestBytes;

        public int MaxConcurrentRequests => Opened().MaxConcurrentRequests;

        public async ValueTask<IDiskSource> OpenHereAsync(CancellationToken cancellationToken)
        {
            await OpenAsync(cancellationToken).ConfigureAwait(false);
            return this;
        }

        public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
            await (await OpenAsync(cancellationToken).ConfigureAwait(false)).ReadAsync(offset, destination, cancellationToken).ConfigureAwait(false);

        private IDiskReader Opened() => Volatile.Read(ref _inner) ?? OpenAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        /// <summary>Opens the file on the host and the tunnel to it, once.</summary>
        private async ValueTask<IDiskReader> OpenAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _inner) is { } opened)
            {
                return opened;
            }

            await _opening.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
                if (_inner is not null)
                {
                    return _inner;
                }

                _file ??= await session._owner.Hosts.OpenFileAsync(session._agent.ProxyId, frozen.Chain[0], null, cancellationToken).ConfigureAwait(false);
                _inner = await _file.OpenReaderAsync(connections, inFlight, cancellationToken).ConfigureAwait(false);
                return _inner;
            }
            finally
            {
                _opening.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            // An open that is under way finishes first, so that what it opened is closed too.
            await _opening.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_inner is not null)
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    if (_file is not null)
                    {
                        await _file.DisposeAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
                {
                    session._log.Warning($"{_file!.Description}: closing it on the host failed ({ex.Message}).");
                }

                lock (session._readers)
                {
                    session._readers.Remove(this);
                }

                _opening.Release();
            }
        }
    }

    /// <summary>
    /// A disk the server reads although the repository is on a proxy (the host agent cannot read it into one itself): not
    /// offered to the proxies.
    /// </summary>
    private sealed class ThroughServer(HostFileReader inner) : IDiskReader
    {
        public long Capacity => inner.Capacity;

        public string TransportName => inner.TransportName;

        public int MaxRequestBytes => inner.MaxRequestBytes;

        public int MaxConcurrentRequests => inner.MaxConcurrentRequests;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => inner.ReadAsync(offset, destination, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
