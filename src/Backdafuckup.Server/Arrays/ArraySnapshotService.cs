using System.Diagnostics;
using System.Globalization;
using Backdafuckup.Core.Arrays;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Repository;
using Backdafuckup.Lvhd;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Arrays;

/// <summary>A step of the array path failed; the VM's disks are read from its VM snapshot instead.</summary>
public sealed class ArrayPathException(string message, string reason, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The reason as a metric label: array_error, no_proxy, iscsi_login, not_found, lun_error.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Reading a VM from an array snapshot failed and its job does not fail over to its VM snapshot: the VM fails.</summary>
public sealed class ArrayPathFailedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Backup from storage snapshots. After a VM's snapshot is taken (the guest is thawed again), its disks are read from an
/// array snapshot of the volumes they lie on, when every disk can be: one array snapshot per volume serves up to
/// <see cref="StorageSystemOptions.MaxVmsPerSnapshot"/> VMs of a job run that arrive within
/// <see cref="StorageSystemOptions.BatchWindowSeconds"/>. The snapshot is presented to a proxy with SAN access; once each
/// VM's chains are found and checked on the LUN, its VM snapshot is released, so the VM snapshot lives only seconds. The
/// last VM of a batch gives the LUN back (device removed on the proxy, presentation and snapshot removed on the array).
/// Whatever does not fit, or fails before the VM snapshot is released, falls back to the normal path with a log line.
/// The disks are found on the LUN by an experimental reader per layout: LVHD (XCP-ng LVM SRs) or VMFS6 (vSphere datastores,
/// through <see cref="IVmfsReader"/> when the build has one).
/// </summary>
public sealed class ArraySnapshotService(
    IDbContextFactory<AppDbContext> dbFactory, StorageSystems systems, ArrayReaderStates readerStates, IProxyPool proxies, Telemetry.BackupMetrics metrics, TimeProvider time,
    ILogger<ArraySnapshotService> logger, IVmfsReader? vmfs = null) : ISnapshotLifecycleHook
{
    /// <summary>How often the expiry of a snapshot still in use is moved forward.</summary>
    internal static readonly TimeSpan ExtendEvery = TimeSpan.FromMinutes(30);

    private readonly Lock _lock = new();
    private readonly List<Batch> _open = [];

    /// <summary>
    /// The VMs of each job run (attempt) that came to this hook, wherever their disks are then read from: once all of the
    /// run did, an open batch waits for no more (one on another array or refused would never join it).
    /// </summary>
    private readonly Dictionary<(Guid Session, int Attempt), (int Count, DateTimeOffset Last)> _arrivals = [];

    /// <summary>
    /// The array path failed for a VM whose job has "Failover to standard backup" off: the VM fails instead of being read from
    /// its VM snapshot (logged as an error).
    /// </summary>
    private static ArrayPathFailedException NoFailover(VmSnapshotContext context, IOperationLog log, string detail, Exception inner)
    {
        var message = $"Backup from storage snapshots failed for {context.Session.Vm.Name}: {detail.TrimEnd('.')}. " +
                      "'Failover to standard backup' is off for this job, so the VM is not read from its VM snapshot instead.";
        log.Error(message);
        return new ArrayPathFailedException(message, inner);
    }

    public async Task<ArrayReadLease?> OnVmSnapshotCreatedAsync(VmSnapshotContext context, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(log);
        var started = Stopwatch.GetTimestamp();
        var snapshotAt = time.GetUtcNow();
        var backup = context.Session;
        Plan plan;
        var changes = new Dictionary<string, ChangedExtents>(StringComparer.Ordinal);
        try
        {
            plan = await PlanAsync(context, cancellationToken).ConfigureAwait(false);
            if (plan.Refusal is { } refusal)
            {
                log.Info($"Backup from storage snapshots: not for {backup.Vm.Name}, {refusal}. Its disks are read from the VM snapshot.");
                WithdrawFromGroup(context);
                Arrived(context);
                return null;
            }

            // What changed is asked while the VM snapshot still exists.
            foreach (var disk in backup.Disks)
            {
                changes[disk.Key] = await backup.GetChangedExtentsAsync(disk, context.Previous.GetValueOrDefault(disk.Key), log, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            WithdrawFromGroup(context);
            Arrived(context);
            throw;
        }

        var batch = Join(context, plan, log, snapshotAt);
        BatchState state;
        try
        {
            state = await batch.Ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ArrayPathException ex)
        {
            await LeaveAsync(batch).ConfigureAwait(false);
            metrics.RecordArrayFallback(plan.System.Name, ex.Reason);
            if (!context.FailoverToStandard)
            {
                throw NoFailover(context, log, ex.Message, ex);
            }

            log.Warning($"Backup from storage snapshots failed for {backup.Vm.Name}: {ex.Message} Its disks are read from the VM snapshot.");
            return null;
        }
        catch
        {
            await LeaveAsync(batch).ConfigureAwait(false);
            throw;
        }

        // Each disk found on the LUN and checked against what the platform reported, before the VM snapshot is given up.
        var readers = new Dictionary<string, OpenedDisk>(StringComparer.Ordinal);
        var writer = ArrayReaderStates.Highest(plan.Disks.Values.Select(d => d.Writer));
        var verifiedRuns = ArrayReaderStates.RunsFor(plan.ReaderState, writer);
        try
        {
            foreach (var disk in backup.Disks)
            {
                var facts = plan.Disks[disk.Key];
                var volume = plan.Volumes[facts.StorageId];
                var lun = state.Luns[volume.VolumeUid];
                readers[disk.Key] = plan.Reader == ArrayReaderStates.Vmfs6
                    ? await OpenVmfsDiskAsync(lun, disk, facts, cancellationToken).ConfigureAwait(false)
                    : await OpenLvhdDiskAsync(lun, disk, facts, cancellationToken).ConfigureAwait(false);
            }

            // A new on-disk format version (an ESXi update, say) starts verify mode again.
            foreach (var version in state.Luns.Values.Select(l => l.VmfsVolume).OfType<Task<IVmfsVolume>>().Where(t => t.IsCompletedSuccessfully).Select(t => t.Result.FormatVersion).Distinct())
            {
                if (await readerStates.ObserveFormatAsync(plan.System.Id, plan.Reader, version, cancellationToken).ConfigureAwait(false) is { } previous)
                {
                    verifiedRuns = 0;
                    log.Info($"Storage system {plan.System.Name}: the datastore format is {version} now (was {previous}); verify mode starts again.");
                }
            }
        }
        catch (Exception ex) when (ex is LvhdRefusedException or VmfsRefusedException or IOException or InvalidDataException or HttpRequestException)
        {
            await CloseAsync(readers.Values).ConfigureAwait(false);
            await LeaveAsync(batch).ConfigureAwait(false);
            var reason = ex switch
            {
                LvhdRefusedException => "lvhd_refused",
                VmfsRefusedException { Kind: VmfsRefusalKinds.Io } => "lun_error",
                VmfsRefusedException { Kind: VmfsRefusalKinds.Unsupported, Reason: { } unsupported } => $"vmfs_unsupported_{unsupported}",
                VmfsRefusedException vmfsRefused => $"vmfs_{vmfsRefused.Kind}",
                _ => "lun_error",
            };
            metrics.RecordArrayFallback(plan.System.Name, reason);
            if (!context.FailoverToStandard)
            {
                throw NoFailover(context, log, $"its disks cannot be read from array snapshot {state.Names} ({ex.Message})", ex);
            }

            var message = $"Backup from storage snapshots: the disks of {backup.Vm.Name} are not read from array snapshot {state.Names} ({ex.Message}). They are read from the VM snapshot.";
            if (ex is VmfsRefusedException { Kind: VmfsRefusalKinds.InUse })
            {
                message += " A host had the disk open for writing when the array snapshot was taken, so it holds no consistent state of it: is the disk independent, or was the VM snapshot not over it?";
            }

            if (ex is VmfsRefusedException { Kind: VmfsRefusalKinds.Unsupported, Reason: { } why })
            {
                message += why switch
                {
                    VmfsUnsupportedReasons.Rdm => " The disk is a raw device mapping: its data lies on a LUN of its own, not in this datastore.",
                    VmfsUnsupportedReasons.Encrypted => " The disk is encrypted or has another I/O filter, so the datastore holds no plain data of it.",
                    VmfsUnsupportedReasons.OtherVmfsVersion => " The datastore is not VMFS6; only VMFS6 datastores are read from array snapshots.",
                    VmfsUnsupportedReasons.VmfsL => " The volume is VMFS-L, ESXi's own system volume, not a datastore.",
                    VmfsUnsupportedReasons.Cowd => " The disk has a legacy sparse (COWD) snapshot delta.",
                    VmfsUnsupportedReasons.ChainLeavesDatastore => " A disk of its snapshot chain lies on another datastore.",
                    _ => " The reader has not verified this layout yet, so it does not read it.",
                };
            }

            if (ex is VmfsRefusedException { Kind: VmfsRefusalKinds.Corrupt })
            {
                log.Error(message);
            }
            else
            {
                log.Warning(message);
            }

            return null;
        }

        // Verify mode: the first backups through this reader compare a sample with the VM snapshot, which still exists.
        var verifications = new Dictionary<string, DiskVerification>(StringComparer.Ordinal);
        var readerName = ArrayReaderStates.DisplayName(plan.Reader);
        if (verifiedRuns < plan.System.Options.ProbationRuns)
        {
            if (verifiedRuns == 0 && writer is not null && plan.ReaderState.WriterRuns?.Keys.FirstOrDefault(w => w != writer) is not null)
            {
                log.Info($"{writer} is new to the {readerName} reader on {plan.System.Name}: datastores it writes are verified on their own ({plan.System.Options.ProbationRuns} backups).");
            }

            try
            {
                foreach (var disk in backup.Disks)
                {
                    var arrayReader = readers[disk.Key].Reader;
                    var c = changes[disk.Key];
                    var regions = VerifyAgainstVmSnapshot.PickRegions(
                        c.IsFull ? c.Allocated ?? readers[disk.Key].Allocated : c.Extents, disk.CapacityBytes, VerifyAgainstVmSnapshot.RegionsPerDisk);
                    if (regions.Count == 0)
                    {
                        continue;
                    }

                    await using var normal = await backup.OpenReaderAsync(disk, new DiskReaderOptions(1, 4), cancellationToken).ConfigureAwait(false);
                    if (normal is not IDiskReader random)
                    {
                        throw new ArrayPathException($"disk {disk.Name} cannot be read at given offsets through {normal.TransportName}, which verify mode needs", "verify_unavailable");
                    }

                    var result = await VerifyAgainstVmSnapshot.RunAsync(arrayReader, random, regions, cancellationToken).ConfigureAwait(false);
                    metrics.RecordArrayVerify(plan.System.Name, VerifyAgainstVmSnapshot.Method, result.Verification.Passed);
                    if (!result.Verification.Passed)
                    {
                        var reason = $"verify mode: disk {disk.Name} of {backup.Vm.Name} read differently from array snapshot {state.Names} than through {random.TransportName} " +
                                     $"in {result.Verification.Mismatches} of {result.Verification.Regions} regions, first {result.FirstMismatch}";
                        await readerStates.TripAsync(plan.System.Id, plan.Reader, reason, CancellationToken.None).ConfigureAwait(false);
                        throw new ArrayPathException(
                            $"{reason}. The {readerName} reader is switched off for {plan.System.Name} until it is turned back on under Storage systems.", "verify_mismatch");
                    }

                    verifications[disk.Key] = result.Verification;
                }
            }
            catch (Exception ex) when (ex is ArrayPathException or IOException or InvalidDataException or HttpRequestException or NotSupportedException or InvalidOperationException)
            {
                await CloseAsync(readers.Values).ConfigureAwait(false);
                await LeaveAsync(batch).ConfigureAwait(false);
                var reason = ex is ArrayPathException path ? path.Reason : "verify_unavailable";
                metrics.RecordArrayFallback(plan.System.Name, reason);
                if (!context.FailoverToStandard)
                {
                    throw NoFailover(context, log, $"{ex.Message}{(ex is ArrayPathException ? string.Empty : " (verify mode could not compare)")}", ex);
                }

                var message = $"Backup from storage snapshots: {ex.Message}{(ex is ArrayPathException ? string.Empty : " (verify mode could not compare)")}. The disks of {backup.Vm.Name} are read from the VM snapshot.";
                if (reason == "verify_mismatch")
                {
                    log.Error(message);
                }
                else
                {
                    log.Warning(message);
                }

                return null;
            }

            var verified = await readerStates.RecordVerifiedAsync(plan.System.Id, plan.Reader, writer, cancellationToken).ConfigureAwait(false);
            log.Info($"Verify mode ({readerName} reader on {plan.System.Name}{(writer is null ? string.Empty : $", {writer}")}, " +
                     $"backup {ArrayReaderStates.RunsFor(verified, writer)} of {plan.System.Options.ProbationRuns}): " +
                     $"{verifications.Values.Sum(v => v.Regions)} region(s) of {backup.Vm.Name} read the same from the array snapshot and from the VM snapshot.");
        }

        // The disks are found on the LUN: the VM snapshot goes now.
        try
        {
            await backup.ReleaseSnapshotAsync(log, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await CloseAsync(readers.Values).ConfigureAwait(false);
            await LeaveAsync(batch).ConfigureAwait(false);
            metrics.RecordArrayFallback(plan.System.Name, "release_failed");
            if (!context.FailoverToStandard)
            {
                throw NoFailover(context, log, $"its VM snapshot could not be released early ({ex.Message})", ex);
            }

            log.Warning($"Backup from storage snapshots: the VM snapshot of {backup.Vm.Name} could not be released early ({ex.Message}); its disks are read from it.");
            return null;
        }

        var lifetime = (backup.Snapshot?.Duration ?? TimeSpan.Zero) + Stopwatch.GetElapsedTime(started);
        metrics.RecordVmSnapshotLifetime(plan.System.Name, "array", lifetime);
        log.Info($"Disks of {backup.Vm.Name} are read from array snapshot {state.Names} on {plan.System.Name} through proxy {state.Proxy.Name}; " +
                 $"the VM snapshot existed {lifetime.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s.");
        return new Lease(this, batch, state, plan, changes, readers, verifications, backup, lifetime);
    }

    private Task TripAsync(Plan plan, string reason, CancellationToken cancellationToken) => readerStates.TripAsync(plan.System.Id, plan.Reader, reason, cancellationToken);

    /// <summary>The VHD chain of an XCP-ng disk in the SR's volume group on the LUN, checked against what XAPI reported.</summary>
    private static async Task<OpenedDisk> OpenLvhdDiskAsync(Lun lun, SnapshotDisk disk, ArrayDiskFacts facts, CancellationToken cancellationToken)
    {
        var chain = await LvhdSnapshot.OpenAsync(
            new DiskReaderBlockSource(lun.Reader), facts.StorageId, [.. facts.Chain.Select(m => new ExpectedVdi(m.Id, m.VirtualSize, m.PhysicalUtilisation))], cancellationToken)
            .ConfigureAwait(false);
        if (chain.Capacity != disk.CapacityBytes)
        {
            throw new LvhdRefusedException($"disk {disk.Name} is {disk.CapacityBytes} bytes, its chain on the LUN {chain.Capacity}");
        }

        return new OpenedDisk(new LvhdDiskReader(chain, lun.Reader), chain.AllocatedExtents, lun, facts);
    }

    /// <summary>
    /// The VMDK under the VM snapshot (the descriptor vim25 named in the snapshot's configuration) on the datastore on the
    /// LUN, its size checked against vim25. The volume is opened once per LUN and shared by the batch's VMs.
    /// </summary>
    private async Task<OpenedDisk> OpenVmfsDiskAsync(Lun lun, SnapshotDisk disk, ArrayDiskFacts facts, CancellationToken cancellationToken)
    {
        var reader = vmfs ?? throw new VmfsRefusedException("this build has no VMFS reader", VmfsRefusalKinds.Unsupported);
        Task<IVmfsVolume> opening;
        lock (lun)
        {
            opening = lun.VmfsVolume ??= reader.OpenVolumeAsync(lun.Reader, $"array snapshot {lun.Snapshot.Name} on {lun.Disk.Description}", CancellationToken.None);
        }

        var volume = await opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        var path = facts.Chain[0].Id;
        var opened = await volume.OpenDiskAsync(path, cancellationToken).ConfigureAwait(false);
        if (opened.Capacity != disk.CapacityBytes)
        {
            await opened.DisposeAsync().ConfigureAwait(false);
            throw new VmfsRefusedException($"disk {disk.Name} ({path}) is {disk.CapacityBytes} bytes in vCenter, {opened.Capacity} on the LUN", VmfsRefusalKinds.Unsupported);
        }

        return new OpenedDisk(opened, opened.AllocatedExtents, lun, facts);
    }

    private static async Task CloseAsync(IEnumerable<OpenedDisk> disks)
    {
        foreach (var disk in disks)
        {
            await disk.Reader.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Whether every disk of the VM can be read from an array snapshot, and from which volumes; or why not.</summary>
    private async Task<Plan> PlanAsync(VmSnapshotContext context, CancellationToken cancellationToken)
    {
        var backup = context.Session;
        if (backup is not IArraySnapshotFacts source)
        {
            return Plan.Refused("its platform cannot read disks from array snapshots");
        }

        if (!backup.CanReleaseEarly)
        {
            return Plan.Refused("its VM snapshot cannot be released before the disks are read (a memory image, or a disk without change tracking)");
        }

        if (backup.Disks.Count == 0)
        {
            return Plan.Refused("it has no disks to read");
        }

        IReadOnlyDictionary<string, ArrayDiskFacts> disks;
        try
        {
            disks = await source.GetArrayDisksAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return Plan.Refused($"the chains of its disks could not be read from the platform ({ex.Message})");
        }

        var outside = backup.Disks.Where(d => !disks.ContainsKey(d.Key)).ToList();
        if (outside.Count > 0)
        {
            return Plan.Refused($"disk(s) {string.Join(", ", outside.Select(d => $"{d.Name} on {d.StorageName}"))} lie on no storage that can be read from array snapshots " +
                                "(XCP-ng LVM over iSCSI or FC, a VMFS datastore on one LUN)");
        }

        var layouts = disks.Values.Select(d => d.Layout).Distinct().ToList();
        var reader = layouts is [StorageLayout.Lvhd] ? ArrayReaderStates.Lvhd : layouts is [StorageLayout.Vmfs6] ? ArrayReaderStates.Vmfs6 : null;
        if (reader is null)
        {
            return Plan.Refused($"its disks lie on {string.Join(" and ", layouts)} storage; XCP-ng LVM storage (LVHD) and VMFS6 datastores are read from array snapshots");
        }

        if (reader == ArrayReaderStates.Vmfs6 && vmfs is null)
        {
            return Plan.Refused("reading VMFS6 datastores from array snapshots needs the OpenVmfs reader, which this build of the server does not include");
        }

        // Trust anchor: the VMFS reader is used only for disks that have a restore point, so every run can be checked against it.
        if (reader == ArrayReaderStates.Vmfs6 && backup.Disks.FirstOrDefault(d => context.Previous.GetValueOrDefault(d.Key) is null) is { } first)
        {
            return Plan.Refused($"disk {first.Name} has no restore point yet; the VMFS reader is used from a disk's second backup on, so that every run is checked against the previous one");
        }

        var storageIds = disks.Values.Select(d => d.StorageId).Distinct(StringComparer.Ordinal).ToList();
        List<StorageVolumeMapping> mappings;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            mappings = await db.StorageVolumes.AsNoTracking()
                .Where(m => m.ConnectionId == context.ConnectionId && m.StorageNativeId != null && storageIds.Contains(m.StorageNativeId))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var volumes = new Dictionary<string, StorageVolumeMapping>(StringComparer.Ordinal);
        foreach (var storageId in storageIds)
        {
            var name = backup.Disks.First(d => disks[d.Key].StorageId == storageId).StorageName;
            var candidates = mappings.Where(m => m.StorageNativeId == storageId).ToList();
            if (candidates.Count == 0)
            {
                return Plan.Refused($"storage {name} lies on no volume of a storage system (Storage systems → refresh the mapping)");
            }

            // A volume replicated to another array (Peer Persistence) lies on both with one WWN: only the side where it is
            // primary may be snapshotted (the secondary is current only while its group runs in sync).
            var mapping = candidates.FirstOrDefault(m => m.ReplicationRole == ArrayReplicationRoles.Primary)
                ?? candidates.FirstOrDefault(m => m.ReplicationRole != ArrayReplicationRoles.Secondary);
            if (mapping is null)
            {
                var secondary = candidates[0];
                return Plan.Refused($"volume {secondary.VolumeName} (storage {name}) is the secondary copy of a replicated volume on the storage system(s) added here; " +
                                    "snapshots are taken only where it is primary: add the array that holds the primary, refresh its mapping and turn the volume on there");
            }

            if (mapping.Refusal is { } refusal)
            {
                return Plan.Refused($"storage {name} on volume {mapping.VolumeName}: {refusal}");
            }

            if (!mapping.Enabled)
            {
                return Plan.Refused($"volume {mapping.VolumeName} (storage {name}) is not turned on for storage snapshots");
            }

            if (disks.Values.Any(d => d.StorageId == storageId && d.Layout != mapping.Layout))
            {
                return Plan.Refused($"storage {name} is {mapping.Layout} by the volume mapping, but {disks.Values.First(d => d.StorageId == storageId).Layout} by the platform now (Storage systems → refresh the mapping)");
            }

            volumes[storageId] = mapping;
        }

        var systemIds = volumes.Values.Select(v => v.StorageSystemId).Distinct().ToList();
        if (systemIds.Count > 1)
        {
            return Plan.Refused($"its disks lie on volumes of {systemIds.Count} storage systems");
        }

        StorageSystemEntity? system;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            system = await db.StorageSystems.AsNoTracking().FirstOrDefaultAsync(s => s.Id == systemIds[0], cancellationToken).ConfigureAwait(false);
        }

        if (system is null)
        {
            return Plan.Refused("the storage system of its volumes was removed");
        }

        if (!system.Options.ExperimentalReaders)
        {
            return Plan.Refused($"reading {ArrayReaderStates.DisplayName(reader)} from array snapshots is experimental; turn on 'Experimental readers' for storage system {system.Name}");
        }

        // The rights the array named at the last check: an account that may only look (browse) would be refused at the first snapshot.
        if (system.Facts is { Privileges.Count: > 0 } facts && !StorageSystems.MayChange(facts.Privileges))
        {
            return Plan.Refused($"the account of storage system {system.Name} may not take snapshots ({string.Join(", ", facts.Privileges)}); it needs the role edit in the domain of the volumes");
        }

        var readerState = ArrayReaderStates.Find(system, reader);
        if (readerState.Tripped)
        {
            return Plan.Refused(
                $"the {ArrayReaderStates.DisplayName(reader)} reader is switched off for storage system {system.Name} since " +
                $"{readerState.TrippedUtc:yyyy-MM-dd HH:mm} UTC ({readerState.TripReason}); turn it back on under Storage systems once the cause is known");
        }

        return new Plan(null, system, volumes, disks, reader, readerState);
    }

    /// <summary>Counts a VM of the run that joined a batch or goes its usual way.</summary>
    private void Arrived(VmSnapshotContext context)
    {
        lock (_lock)
        {
            CountArrival(context);
        }
    }

    /// <summary>
    /// Counts a VM of the run (under the lock), once it joined a batch or was refused, never before: counted at the entry,
    /// the last VM would close a batch it is about to join. When all came, the run's open batches outside a planned group
    /// stop waiting (a group's batch knows its own VMs).
    /// </summary>
    private void CountArrival(VmSnapshotContext context)
    {
        var now = time.GetUtcNow();
        foreach (var old in _arrivals.Where(a => now - a.Value.Last > TimeSpan.FromHours(6)).Select(a => a.Key).ToList())
        {
            _arrivals.Remove(old);
        }

        var key = (context.SessionId, context.Attempt);
        var count = _arrivals.GetValueOrDefault(key).Count + 1;
        _arrivals[key] = (count, now);
        if (context.RunVms > 0 && count >= context.RunVms)
        {
            foreach (var batch in _open.Where(b => b.SessionId == context.SessionId && b.GroupId is null))
            {
                batch.Full.TrySetResult();
            }
        }
    }

    /// <summary>VMs of planned groups that dropped out before their group's batch was opened, per (group, attempt).</summary>
    private readonly Dictionary<(Guid Group, int Attempt), int> _withdrawn = [];

    public void Withdraw(Guid sessionId, int attempt, Guid groupId)
    {
        lock (_lock)
        {
            if (_open.FirstOrDefault(b => !b.Closed && b.GroupId == groupId && b.Attempt == attempt) is { } batch)
            {
                batch.Withdrawn++;
                if (batch.Members.Count + batch.Withdrawn >= batch.Capacity)
                {
                    batch.Full.TrySetResult();
                }
            }
            else
            {
                _withdrawn[(groupId, attempt)] = _withdrawn.GetValueOrDefault((groupId, attempt)) + 1;
            }
        }
    }

    private void WithdrawFromGroup(VmSnapshotContext context)
    {
        if (context.GroupId is { } group)
        {
            Withdraw(context.SessionId, context.Attempt, group);
        }
    }

    /// <summary>Whether every VM of the run came to the hook (a batch opened now waits for no one).</summary>
    private bool AllArrived(VmSnapshotContext context) =>
        context.RunVms > 0 && _arrivals.GetValueOrDefault((context.SessionId, context.Attempt)).Count >= context.RunVms;

    /// <summary>Joins the open batch of this job run on this storage system, or opens one (which then waits for others).</summary>
    private Batch Join(VmSnapshotContext context, Plan plan, IOperationLog log, DateTimeOffset snapshotAt)
    {
        Batch? batch;
        var start = false;
        lock (_lock)
        {
            // A planned group: its own batch, which waits for every VM of the group; else whatever batch of the run is open.
            batch = context.GroupId is { } group
                ? _open.FirstOrDefault(b => !b.Closed && b.GroupId == group && b.Attempt == context.Attempt && b.System.Id == plan.System.Id)
                : _open.FirstOrDefault(b => !b.Closed && b.GroupId is null && b.SessionId == context.SessionId && b.System.Id == plan.System.Id && b.Members.Count < b.Capacity);
            if (batch is null)
            {
                var capacity = context.GroupId is not null
                    ? Math.Max(1, context.GroupSize)
                    : Math.Clamp(Math.Min(plan.System.Options.MaxVmsPerSnapshot, context.MaxPeers), 1, 64);
                batch = new Batch(Guid.CreateVersion7(), context.SessionId, plan.System, capacity, context.Hypervisor, context.GroupId, context.Attempt)
                {
                    Withdrawn = context.GroupId is { } g && _withdrawn.Remove((g, context.Attempt), out var gone) ? gone : 0,
                };
                _open.Add(batch);
                start = true;
            }

            batch.Members.Add(new Member(context, plan, log, snapshotAt));
            batch.Users++;
            batch.LastJoin = time.GetUtcNow();
            CountArrival(context);
            if (batch.Members.Count + batch.Withdrawn >= batch.Capacity || (batch.GroupId is null && AllArrived(context)))
            {
                batch.Full.TrySetResult();
            }
        }

        if (start)
        {
            _ = Task.Run(() => RunBatchAsync(batch));
        }

        return batch;
    }

    /// <summary>
    /// Waits for the batch to fill, then takes the snapshot and presents it to a proxy. The window is how long it waits for
    /// its next VM: the VM snapshots of a group on one storage come one after another, so a big group takes longer than
    /// one window and keeps waiting while its VMs keep coming.
    /// </summary>
    private async Task RunBatchAsync(Batch batch)
    {
        var window = TimeSpan.FromSeconds(Math.Max(0, batch.System.Options.BatchWindowSeconds));
        if (batch.Capacity > 1 && window > TimeSpan.Zero)
        {
            while (!batch.Full.Task.IsCompleted)
            {
                DateTimeOffset last;
                lock (_lock)
                {
                    last = batch.LastJoin;
                }

                var left = last + window - time.GetUtcNow();
                if (left <= TimeSpan.Zero)
                {
                    break;
                }

                await Task.WhenAny(batch.Full.Task, Task.Delay(left, time)).ConfigureAwait(false);
            }
        }

        List<Member> members;
        lock (_lock)
        {
            batch.Closed = true;
            _open.Remove(batch);
            members = [.. batch.Members];
        }

        var log = new FanOutLog([.. members.Select(m => m.Log)], logger);
        var state = new BatchState(batch.System);
        try
        {
            await TakeAsync(batch, members, state, log).ConfigureAwait(false);
            batch.Ready.TrySetResult(state);
        }
        catch (Exception ex)
        {
            var failure = ex as ArrayPathException ?? new ArrayPathException($"{ex.Message} (storage system {Where(batch.System)}).", "array_error", ex);
            batch.Ready.TrySetException(failure);
        }

        bool cleanup;
        lock (_lock)
        {
            cleanup = batch.Users == 0 && !batch.CleanedUp;
            batch.CleanedUp |= cleanup;
        }

        if (!cleanup && batch.Ready.Task.IsFaulted)
        {
            // Nobody reads a failed batch: what it made goes now (members only leave it).
            lock (_lock)
            {
                cleanup = !batch.CleanedUp;
                batch.CleanedUp = true;
            }
        }

        if (cleanup)
        {
            await CleanupAsync(batch, state, log).ConfigureAwait(false);
        }
    }

    private async Task TakeAsync(Batch batch, List<Member> members, BatchState state, IOperationLog log)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = timeout.Token;
        var first = members[0].Context;
        var system = batch.System;
        state.Array = await systems.OpenAsync(system.Id, ct).ConfigureAwait(false);
        state.Ledger = new TrackingLedger(new DbArtifactLedger(dbFactory, first.ConnectionId, first.SessionId, null, time, system.Id));

        var wanted = members.SelectMany(m => m.Plan.Volumes.Values).GroupBy(v => v.VolumeUid, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var volumes = await state.Array.FindVolumesByWwnAsync([.. wanted.Select(v => v.Wwn)], ct).ConfigureAwait(false);
        var missing = wanted.Where(w => !volumes.Any(v => Wwns.Normalize(v.Wwn) == w.Wwn)).ToList();
        if (missing.Count > 0)
        {
            throw new ArrayPathException(
                $"Volume(s) {string.Join(", ", missing.Select(m => $"{m.VolumeName} (WWN {m.Wwn})"))} not found on storage system {system.Name} ({system.Address}).", "not_found");
        }

        // The mapping said primary; replication may have switched sides since (a failover). Then nothing is taken here.
        if (volumes.FirstOrDefault(v => v.ReplicationRole == ArrayReplicationRoles.Secondary && wanted.Any(w => Wwns.Normalize(v.Wwn) == w.Wwn)) is { } switched)
        {
            throw new ArrayPathException(
                $"Volume {switched.Name} (WWN {Wwns.Normalize(switched.Wwn)}) is now the secondary copy on storage system {system.Name} ({system.Address}): its replication " +
                "switched sides since the mapping was refreshed. Nothing was snapshotted; refresh the mappings and turn the volume on where it is primary.", "replication_secondary");
        }

        var portals = (await state.Array.GetIscsiPortalsAsync(ct).ConfigureAwait(false)).Where(p => p.TargetIqn is { Length: > 0 }).ToList();
        if (portals.Count == 0)
        {
            throw new ArrayPathException($"Storage system {system.Name} ({system.Address}) reports no iSCSI port with a target name.", "array_error");
        }

        var preferred = members.Select(m => m.Context.PreferredProxyId).FirstOrDefault(id => id is not null);
        // The SAN proxy is chosen automatically (one array snapshot serves the VMs of several jobs); one left out of automatic
        // selection is a candidate when one of these jobs names it.
        var named = members.SelectMany(m => m.Context.AllowedProxyIds ?? []).ToHashSet();
        (state.Proxy, state.HostName, state.Portals) = await ChooseProxyAsync(state.Array, system, [.. portals.Select(p => p.Address).Distinct(StringComparer.Ordinal)], preferred, named, log, ct)
            .ConfigureAwait(false);
        MarkBusy(state.Proxy.Id);

        // Not sooner than the gap after the last VM snapshot: measured on VMFS, a disk's block map is in place on the LUN within
        // 0.6-2 s after the host closed it for writing (the VM snapshot), not necessarily at once.
        var ready = members.Max(m => m.SnapshotAt) + TimeSpan.FromSeconds(Math.Max(0, system.Options.MinSecondsAfterVmSnapshot));
        if (ready - time.GetUtcNow() is { Ticks: > 0 } wait)
        {
            await Task.Delay(wait, time, ct).ConfigureAwait(false);
        }

        // The snapshot, while no snapshot of ours is half done on these storages.
        var storages = members.SelectMany(m => m.Plan.Volumes.Keys).Distinct(StringComparer.Ordinal).ToList();
        var hold = batch.Hypervisor is IStorageSnapshotGate gate ? await gate.HoldAsync(storages, ct).ConfigureAwait(false) : null;
        var watch = Stopwatch.StartNew();
        try
        {
            state.Snapshots = await state.Array.CreateSnapshotsAsync(
                new ArraySnapshotRequest(volumes, $"bdfu-{batch.Id.ToString("N", CultureInfo.InvariantCulture)[^8..]}", $"session={first.SessionId}", ReadOnly: true,
                    TimeSpan.FromHours(Math.Max(1, system.Options.ExpiryHours))),
                state.Ledger, log, ct).ConfigureAwait(false);
        }
        finally
        {
            if (hold is not null)
            {
                await hold.DisposeAsync().ConfigureAwait(false);
            }
        }

        state.TakenUtc = time.GetUtcNow();
        metrics.RecordArraySnapshot(system.Name, watch.Elapsed, members.Count);
        var oldest = time.GetUtcNow() - members.Min(m => m.SnapshotAt);
        log.Info($"Array snapshot {state.Names} of {string.Join(", ", volumes.Select(v => v.Name))} on {system.Name} taken in " +
                 $"{watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s for {members.Count} VM(s)" +
                 (members.Count > 1 ? $" ({string.Join(", ", members.Select(m => m.Context.Session.Vm.Name).Order(StringComparer.OrdinalIgnoreCase))}; the oldest VM snapshot had waited {oldest.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s)" : string.Empty) +
                 (batch.Withdrawn > 0 ? $"; {batch.Withdrawn} VM(s) of the group dropped out before" : string.Empty) + ".");
        state.StartExtending(time, TimeSpan.FromHours(Math.Max(1, system.Options.ExpiryHours)), logger);

        // Presented to the proxy's host object, logged in, opened read-only on the proxy.
        foreach (var snapshot in state.Snapshots)
        {
            var presentation = await state.Array.PresentAsync(snapshot, state.HostName, state.Ledger, ct).ConfigureAwait(false);
            state.Presentations.Add(presentation);
            log.Info($"Array snapshot {snapshot.Name} presented to host object {state.HostName} (proxy {state.Proxy.Name}) as LUN {presentation.Lun}.");
        }

        // Each array port is a target of its own; the LUN is reachable as long as one of them is (the other paths are MPIO's).
        var failed = new List<string>();
        var targets = portals.GroupBy(p => p.TargetIqn!, StringComparer.Ordinal).ToList();
        foreach (var target in targets)
        {
            try
            {
                await proxies.LoginIscsiAsync(state.Proxy.Id, [.. target.Select(p => p.Address)], target.Key, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
            {
                failed.Add($"{target.Key}: {ex.Message}");
            }
        }

        if (failed.Count == targets.Count)
        {
            throw new ArrayPathException($"Proxy {state.Proxy.Name} could not log in to {Where(system)}: {string.Join("; ", failed)}", "iscsi_login");
        }

        if (failed.Count > 0)
        {
            log.Warning($"Proxy {state.Proxy.Name} reaches {targets.Count - failed.Count} of {targets.Count} iSCSI targets of {Where(system)}; not: {string.Join("; ", failed)}");
        }

        foreach (var snapshot in state.Snapshots)
        {
            var size = volumes.First(v => v.Uid == snapshot.SourceUid).SizeBytes;
            IProxyDisk disk;
            try
            {
                disk = await proxies.AttachAsync(state.Proxy.Id, Wwns.Normalize(snapshot.Wwn), size, writable: false, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
            {
                throw new ArrayPathException($"Proxy {state.Proxy.Name} does not see snapshot {snapshot.Name} (WWN {snapshot.Wwn}, LUN of host {state.HostName}): {ex.Message}", "lun_error", ex);
            }

            var lun = new Lun(snapshot, disk);
            state.Luns[snapshot.SourceUid] = lun;
            lun.Reader = await disk.OpenReaderAsync(4, 8, ct).ConfigureAwait(false);
        }
    }

    /// <summary>"name (address)", or the address alone when the system is named after it.</summary>
    private static string Where(StorageSystemEntity system) =>
        string.Equals(system.Name, system.Address, StringComparison.OrdinalIgnoreCase) ? system.Name : $"{system.Name} ({system.Address})";

    /// <summary>A connected proxy with SAN access whose iSCSI initiator a host object of the array lists.</summary>
    /// <remarks>
    /// Of those, one that reaches the array's iSCSI addresses (each proxy tries a TCP connection, seconds, no login); one
    /// that cannot say (an older agent) comes next; one that reaches none is named in the log and not used. The proxy that
    /// holds the job's repository (<paramref name="preferred"/>) is tried first, so the disks are backed up there; when it
    /// is not used, the log says why.
    /// </remarks>
    private async Task<(ProxyInfo Proxy, string HostName, IReadOnlyList<string> Portals)> ChooseProxyAsync(
        IStorageArraySession array, StorageSystemEntity system, IReadOnlyList<string> portals, Guid? preferred, IReadOnlySet<Guid> named, IOperationLog log, CancellationToken ct)
    {
        // Why the proxy holding the repository was not chosen, as found on the way.
        string? notChosen = null;
        var chosen = await ChooseAsync().ConfigureAwait(false);
        if (preferred is { } wanted && chosen.Proxy.Id != wanted)
        {
            var holder = proxies.Connected().FirstOrDefault(p => p.Id == wanted);
            log.Info(holder is null
                ? $"The proxy that holds the repository is not connected: proxy {chosen.Proxy.Name} reads from {Where(system)}, and the data passes this server."
                : $"Proxy {holder.Name}, which holds the repository, does not read from {Where(system)} ({notChosen ?? "another proxy answered first"}): " +
                  $"proxy {chosen.Proxy.Name} does, and the data passes this server.");
        }

        return chosen;

        async Task<(ProxyInfo Proxy, string HostName, IReadOnlyList<string> Portals)> ChooseAsync()
        {
            // Those automatic selection may pick, and those the jobs name.
            var all = proxies.Connected();
            var connected = all.Where(p => p.Automatic || named.Contains(p.Id)).ToList();
            if (preferred is { } id && all.FirstOrDefault(p => p.Id == id) is { } holder)
            {
                if (!holder.Automatic && !named.Contains(holder.Id))
                {
                    notChosen = "it is left out of automatic proxy selection";
                }
                else if (!holder.Capabilities.Contains(ProxyAgentProtocol.CapabilitySan, StringComparer.Ordinal) || holder.InitiatorName is not { Length: > 0 })
                {
                    notChosen = holder.SanRefusal?.Replace("\n", "; ", StringComparison.Ordinal) ?? "it has no SAN access";
                }
            }

            var san = connected.Where(p => p.Capabilities.Contains(ProxyAgentProtocol.CapabilitySan, StringComparer.Ordinal) && p.InitiatorName is { Length: > 0 }).ToList();
            if (san.Count == 0)
            {
                var why = all.Count == 0 ? "no proxy is connected" : string.Join("; ", all.Select(p =>
                    $"{p.Name}: {(!p.Automatic && !named.Contains(p.Id) ? "left out of automatic proxy selection" : p.SanRefusal?.Replace("\n", "; ", StringComparison.Ordinal) ?? "no SAN access")}"));
                throw new ArrayPathException($"No proxy with SAN access ({why}).", "no_proxy");
            }

            var hosts = await array.ListHostsAsync(ct).ConfigureAwait(false);
            if (preferred is { } holderId && san.FirstOrDefault(p => p.Id == holderId) is { } sanHolder &&
                !hosts.Any(h => h.IscsiNames.Contains(sanHolder.InitiatorName!, StringComparer.OrdinalIgnoreCase)))
            {
                notChosen = $"no host object on {system.Name} lists its iSCSI initiator {sanHolder.InitiatorName}";
            }

            var listed = san.OrderBy(p => p.Id == preferred ? 0 : 1).ThenBy(p => Busy(p.Id))
                .Select(p => (Proxy: p, Host: hosts.FirstOrDefault(h => h.IscsiNames.Contains(p.InitiatorName!, StringComparer.OrdinalIgnoreCase))))
                .Where(c => c.Host is not null).ToList();
            if (listed.Count == 0)
            {
                throw new ArrayPathException(
                    $"No host object on storage system {system.Name} ({system.Address}) lists the iSCSI initiator of a proxy with SAN access: " +
                    $"{string.Join(", ", san.Select(p => $"{p.Name} {p.InitiatorName}"))}.", "no_proxy");
            }

            var unknown = new List<(ProxyInfo Proxy, ArrayHost Host)>();
            var unreachable = new List<string>();
            foreach (var (proxy, host) in listed)
            {
                var reach = await proxies.ProbeIscsiAsync(proxy.Id, portals, ct).ConfigureAwait(false);
                if (reach is null)
                {
                    unknown.Add((proxy, host!));
                }
                else if (reach.Reached.Count > 0)
                {
                    if (unreachable.Count > 0)
                    {
                        log.Info($"Proxy {proxy.Name} reads from {Where(system)}; not used: {string.Join("; ", unreachable)}.");
                    }

                    return (proxy, host!.Name, reach.Reached);
                }
                else
                {
                    unreachable.Add($"{proxy.Name} reaches none of its iSCSI addresses ({string.Join(", ", reach.Unreached)}; its own addresses: {string.Join(", ", reach.Addresses)})");
                    if (proxy.Id == preferred)
                    {
                        notChosen = $"it reaches none of the array's iSCSI addresses ({string.Join(", ", reach.Unreached)})";
                    }
                }
            }

            if (unknown.Count > 0)
            {
                return (unknown[0].Proxy, unknown[0].Host.Name, portals);
            }

            throw new ArrayPathException($"No proxy reaches the iSCSI addresses of {Where(system)}: {string.Join("; ", unreachable)}.", "no_proxy");
        }
    }

    /// <summary>Batches currently reading through a proxy (the least busy proxy is chosen).</summary>
    private int Busy(Guid proxyId)
    {
        lock (_lock)
        {
            return _busy.GetValueOrDefault(proxyId);
        }
    }

    private readonly Dictionary<Guid, int> _busy = [];

    private async Task LeaveAsync(Batch batch)
    {
        bool cleanup;
        lock (_lock)
        {
            batch.Users--;
            cleanup = batch.Users == 0 && batch.Ready.Task.IsCompletedSuccessfully && !batch.CleanedUp;
            batch.CleanedUp |= cleanup;
        }

        if (cleanup)
        {
            var state = batch.Ready.Task.Result;
            await CleanupAsync(batch, state, new FanOutLog([], logger)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gives the LUNs back in reverse order of creation: readers and devices on the proxy, presentations, snapshots. A step
    /// that fails leaves its ledger row for the background cleanup (and the array's expiry removes the snapshot anyway).
    /// </summary>
    private async Task CleanupAsync(Batch batch, BatchState state, IOperationLog log)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        await state.StopExtendingAsync().ConfigureAwait(false);
        foreach (var lun in state.Luns.Values)
        {
            try
            {
                if (lun.VmfsVolume is { IsCompletedSuccessfully: true } volume)
                {
                    await volume.Result.DisposeAsync().ConfigureAwait(false);
                }

                if (lun.Reader is not null)
                {
                    await lun.Reader.DisposeAsync().ConfigureAwait(false);
                }

                await lun.Disk.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Closing snapshot LUN {Snapshot} on proxy {Proxy} failed", lun.Snapshot.Name, state.Proxy?.Name);
            }
        }

        if (state.Array is not { } array || state.Ledger is not { } ledger)
        {
            return;
        }

        foreach (var presentation in Enumerable.Reverse(state.Presentations))
        {
            await RemoveAsync(ledger, presentation.Uid, () => array.UnpresentAsync(presentation, ct), $"presentation of {presentation.VolumeName} to {presentation.HostName}", batch, log)
                .ConfigureAwait(false);
        }

        foreach (var snapshot in Enumerable.Reverse(state.Snapshots))
        {
            await RemoveAsync(ledger, snapshot.Uid, () => array.DeleteSnapshotAsync(snapshot, ct), $"snapshot {snapshot.Name}", batch, log).ConfigureAwait(false);
        }

        // Windows keeps an unpresented disk until its next rescan (Linux deleted the device on release already).
        if (state.Proxy is { } presentedTo && state.Presentations.Count > 0)
        {
            await proxies.RescanAsync(presentedTo.Id, ct).ConfigureAwait(false);
        }

        await array.DisposeAsync().ConfigureAwait(false);
        if (state.Proxy is { } proxy)
        {
            lock (_lock)
            {
                _busy[proxy.Id] = Math.Max(0, _busy.GetValueOrDefault(proxy.Id) - 1);
            }
        }
    }

    private async Task RemoveAsync(TrackingLedger ledger, string uid, Func<Task> remove, string what, Batch batch, IOperationLog log)
    {
        try
        {
            await remove().ConfigureAwait(false);
            await ledger.DoneAsync(uid).ConfigureAwait(false);
            log.Info($"Storage system {Where(batch.System)}: {what} removed.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.Warning($"Storage system {Where(batch.System)}: {what} could not be removed ({ex.Message}); it is removed in the background.");
            await ledger.PendingAsync(uid).ConfigureAwait(false);
        }
    }

    /// <summary>Counts a proxy as busy from the moment a batch chose it.</summary>
    private void MarkBusy(Guid proxyId)
    {
        lock (_lock)
        {
            _busy[proxyId] = _busy.GetValueOrDefault(proxyId) + 1;
        }
    }

    /// <param name="Reader">The experimental reader the disks need (<see cref="ArrayReaderStates.Lvhd"/>), and its state on the system.</param>
    private sealed record Plan(
        string? Refusal, StorageSystemEntity System, IReadOnlyDictionary<string, StorageVolumeMapping> Volumes, IReadOnlyDictionary<string, ArrayDiskFacts> Disks,
        string Reader = ArrayReaderStates.Lvhd, StorageReaderState ReaderState = null!)
    {
        public static Plan Refused(string reason) => new(reason, null!, new Dictionary<string, StorageVolumeMapping>(), new Dictionary<string, ArrayDiskFacts>());
    }

    /// <param name="SnapshotAt">When the VM snapshot was there (the hook was called right after it).</param>
    private sealed record Member(VmSnapshotContext Context, Plan Plan, IOperationLog Log, DateTimeOffset SnapshotAt);

    private sealed class Batch(Guid id, Guid sessionId, StorageSystemEntity system, int capacity, IHypervisorSession hypervisor, Guid? groupId = null, int attempt = 1)
    {
        public Guid Id { get; } = id;

        /// <summary>The planned group of VMs on the same volumes (null: whatever VMs of the run come within the window).</summary>
        public Guid? GroupId { get; } = groupId;

        public int Attempt { get; } = attempt;

        /// <summary>VMs of the group that will not come.</summary>
        public int Withdrawn { get; set; }

        /// <summary>When the last VM joined (the window counts from it).</summary>
        public DateTimeOffset LastJoin { get; set; }

        public Guid SessionId { get; } = sessionId;

        public StorageSystemEntity System { get; } = system;

        public int Capacity { get; } = capacity;

        public IHypervisorSession Hypervisor { get; } = hypervisor;

        public List<Member> Members { get; } = [];

        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<BatchState> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>No more VMs join.</summary>
        public bool Closed { get; set; }

        /// <summary>Members that have not given their share back.</summary>
        public int Users { get; set; }

        public bool CleanedUp { get; set; }
    }

    private sealed class Lun(ArraySnapshot snapshot, IProxyDisk disk)
    {
        public ArraySnapshot Snapshot { get; } = snapshot;

        public IProxyDisk Disk { get; } = disk;

        /// <summary>The VMFS datastore on the LUN, opened by the first VM that needs it (under a lock on the Lun).</summary>
        public Task<IVmfsVolume>? VmfsVolume { get; set; }

        public IDiskReader Reader { get; set; } = null!;
    }

    /// <summary>What a batch made: the array session, snapshots, presentations, the proxy and the opened LUNs by source volume.</summary>
    private sealed class BatchState(StorageSystemEntity system)
    {
        private CancellationTokenSource? _extend;
        private Task? _extending;

        public StorageSystemEntity System { get; } = system;

        public IStorageArraySession? Array { get; set; }

        public TrackingLedger? Ledger { get; set; }

        public ProxyInfo Proxy { get; set; } = null!;

        public string HostName { get; set; } = string.Empty;

        /// <summary>The array's iSCSI portals the proxy reaches (all of them when it could not say).</summary>
        public IReadOnlyList<string> Portals { get; set; } = [];

        public IReadOnlyList<ArraySnapshot> Snapshots { get; set; } = [];

        public List<ArrayPresentation> Presentations { get; } = [];

        public Dictionary<string, Lun> Luns { get; } = new(StringComparer.Ordinal);

        public string Names => string.Join(", ", Snapshots.Select(s => s.Name));

        public DateTimeOffset TakenUtc { get; set; }

        /// <summary>Moves the expiry forward every half hour while the snapshots are read.</summary>
        public void StartExtending(TimeProvider time, TimeSpan expiry, ILogger logger)
        {
            _extend = new CancellationTokenSource();
            var stop = _extend.Token;
            _extending = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(ExtendEvery, time, stop).ConfigureAwait(false);
                        foreach (var snapshot in Snapshots)
                        {
                            try
                            {
                                await Array!.ExtendExpiryAsync(snapshot, expiry, stop).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                logger.LogWarning(ex, "Extending the expiry of array snapshot {Snapshot} on {System} failed", snapshot.Name, System.Name);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Read; the snapshots are removed now.
                }
            }, CancellationToken.None);
        }

        public async Task StopExtendingAsync()
        {
            if (_extend is null)
            {
                return;
            }

            await _extend.CancelAsync().ConfigureAwait(false);
            await (_extending ?? Task.CompletedTask).ConfigureAwait(false);
            _extend.Dispose();
            _extend = null;
        }
    }

    /// <summary>A disk found on the LUN: its reader (owned by the lease), the areas that hold data, its LUN and what the platform reported of it.</summary>
    private sealed record OpenedDisk(IDiskReader Reader, IReadOnlyList<Core.Extents.DiskExtent> Allocated, Lun Lun, ArrayDiskFacts Facts);

    /// <summary>The lease's reader handed to the backup, which disposes what it is given; the lease closes the real one.</summary>
    private class BorrowedReader(IDiskReader inner) : IDiskReader
    {
        public long Capacity => inner.Capacity;

        public string TransportName => inner.TransportName;

        public int MaxRequestBytes => inner.MaxRequestBytes;

        public int MaxConcurrentRequests => inner.MaxConcurrentRequests;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => inner.ReadAsync(offset, destination, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// The lease's reader, and how the proxy the LUN is open on reads the disk itself (spec 2026-11-24-1246, stage 4): a
    /// backup into a repository that proxy holds runs there; this reader is for the checks, and for a fallback here.
    /// </summary>
    private sealed class BorrowedOnProxy(IDiskReader inner, ProxyDiskLocation location, DirectDiskSource direct) : BorrowedReader(inner), IProxyDiskSource
    {
        public ProxyDiskLocation? Location => location;

        public DirectDiskSource? Direct => direct;
    }

    /// <summary>One VM's disks read from the batch's LUNs; disposing gives its share of the batch back.</summary>
    private sealed class Lease(
        ArraySnapshotService owner, Batch batch, BatchState state, Plan plan, IReadOnlyDictionary<string, ChangedExtents> changes, IReadOnlyDictionary<string, OpenedDisk> disks,
        IReadOnlyDictionary<string, DiskVerification> verifications, IVmBackupSession backup, TimeSpan lifetime) : ArrayReadLease
    {
        public override DiskVerification? GetVerification(SnapshotDisk disk) => verifications.GetValueOrDefault(disk.Key);

        public override Task ReportMismatchAsync(SnapshotDisk disk, string details, CancellationToken cancellationToken) =>
            owner.TripAsync(plan, $"disk {disk.Name} of {backup.Vm.Name}: {details}", cancellationToken);

        public override string Reader => ArrayReaderStates.DisplayName(plan.Reader);

        private int _disposed;

        public override string Description => $"array snapshot {state.Names} on {plan.System.Name}";

        public override string Transport => plan.Reader == ArrayReaderStates.Vmfs6 ? "array-vmfs" : "array-lvhd";

        public override IReadOnlyList<string> Portals => state.Portals;

        public override ArraySnapshotInfo Info => new()
        {
            System = plan.System.Name,
            Kind = plan.System.Kind,
            Snapshots = [.. state.Snapshots.Select(s => s.Name)],
            TakenUtc = state.TakenUtc,
            Method = plan.Reader,
            VmSnapshotLifetime = lifetime,
        };

        /// <summary>The changes asked before the VM snapshot went; a full read covers only the blocks the chain holds.</summary>
        public override ChangedExtents GetChangedExtents(SnapshotDisk disk) =>
            changes[disk.Key] is { IsFull: true, Allocated: null } full ? full with { Allocated = disks[disk.Key].Allocated } : changes[disk.Key];

        public override ChangeToken? GetNewChangeToken(SnapshotDisk disk) => backup.GetNewChangeToken(disk);

        /// <summary>
        /// The disk's reader; when the proxy the LUN is open on holds the repository and reads sources itself, also how it
        /// reads the disk there (stage 4).
        /// </summary>
        public override Task<IDiskSource> OpenReaderAsync(SnapshotDisk disk, DiskReaderOptions options, CancellationToken cancellationToken)
        {
            var opened = disks[disk.Key];
            // On the repository's proxy itself (stage 4, when it reads sources), or on another for a backup from proxy to proxy (stage 5).
            if (options.DirectProxyId is { } holder && opened.Lun.Disk.Location is { } location && location.ProxyId == state.Proxy.Id &&
                (holder == state.Proxy.Id ? options.DirectSources : state.Proxy.Capabilities.Contains(ProxyCapabilities.DirectSources, StringComparer.Ordinal)))
            {
                return Task.FromResult<IDiskSource>(new BorrowedOnProxy(opened.Reader, location, new DirectDiskSource
                {
                    Kind = plan.Reader == ArrayReaderStates.Vmfs6 ? DirectSourceKinds.Vmfs : DirectSourceKinds.Lvhd,
                    Handle = location.Handle,
                    Array = opened.Facts,
                    Where = $"array snapshot {opened.Lun.Snapshot.Name} ({opened.Lun.Disk.Description})",
                }));
            }

            return Task.FromResult<IDiskSource>(new BorrowedReader(opened.Reader));
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await CloseAsync(disks.Values).ConfigureAwait(false);
                await owner.LeaveAsync(batch).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Keeps the ledger row of each array object by its uid, to close it after the object is removed.</summary>
    private sealed class TrackingLedger(IArtifactLedger inner) : IArtifactLedger
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, Guid> _rows = new(StringComparer.Ordinal);

        public Task<Guid> RecordAsync(string kind, string nativeId, string? nativeRef, string? data, CancellationToken cancellationToken) =>
            inner.RecordAsync(kind, nativeId, nativeRef, data, cancellationToken);

        public async Task UpdateAsync(Guid artifactId, ArtifactState state, string? nativeId, CancellationToken cancellationToken)
        {
            await inner.UpdateAsync(artifactId, state, nativeId, cancellationToken).ConfigureAwait(false);
            if (nativeId is { Length: > 0 })
            {
                lock (_lock)
                {
                    _rows[nativeId] = artifactId;
                }
            }
        }

        public Task DoneAsync(string uid) => SetAsync(uid, ArtifactState.Done);

        public Task PendingAsync(string uid) => SetAsync(uid, ArtifactState.CleanupPending);

        private Task SetAsync(string uid, ArtifactState state)
        {
            Guid row;
            lock (_lock)
            {
                if (!_rows.TryGetValue(uid, out row))
                {
                    return Task.CompletedTask;
                }
            }

            return inner.UpdateAsync(row, state, null, CancellationToken.None);
        }
    }

    /// <summary>Writes batch messages into the log of every VM of the batch (and the server log when none is left).</summary>
    private sealed class FanOutLog(IReadOnlyList<IOperationLog> logs, ILogger logger) : IOperationLog
    {
        public void Write(LogSeverity severity, string message, string? key = null)
        {
            if (logs.Count == 0)
            {
                logger.Log(severity switch { LogSeverity.Error => LogLevel.Error, LogSeverity.Warning => LogLevel.Warning, _ => LogLevel.Information }, "{Message}", message);
            }

            foreach (var log in logs)
            {
                log.Write(severity, message, key);
            }
        }
    }
}
