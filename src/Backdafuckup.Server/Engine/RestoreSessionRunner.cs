using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.DataMover;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>Restores a whole VM from a restore point to the original or an alternate location.</summary>
public sealed partial class RestoreSessionRunner(
    IDbContextFactory<AppDbContext> dbFactory,
    ConnectionManager connections,
    SessionEventWriter events,
    SessionTracker tracker,
    Telemetry.BackupMetrics metrics,
    TimeProvider time,
    Backdafuckup.FileLevel.ChunkCache cache,
    RestorePointAccess access,
    DataPaths dataPaths)
{
    public async Task<(SessionState State, string Summary)> RunAsync(SessionEntity session, CancellationToken cancellationToken)
    {
        var request = JsonSerializer.Deserialize<RestoreRequestDto>(session.Parameters ?? "null")
            ?? throw new InvalidOperationException("The restore session has no parameters.");
        return request.KubernetesCluster is { } cluster
            ? await RunClusterAsync(session, request, cluster, cancellationToken).ConfigureAwait(false)
            : await RestorePointAsync(session, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores one restore point (a VM or a namespace) as a task of the session.</summary>
    private async Task<(SessionState State, string Summary)> RestorePointAsync(SessionEntity session, RestoreRequestDto request, CancellationToken cancellationToken)
    {
        RestorePointEntity point;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            point = await db.RestorePoints.Include(r => r.Disks).AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == request.RestorePointId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("The restore point no longer exists.");
        }

        return await RestoreAsync(session, request, point, token => access.OpenRestorePointAsync(point, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Restores a VM or namespace from a restore point that <paramref name="open"/> opens: from its repository, or from
    /// the cache a tape copy was read into.
    /// </summary>
    internal async Task<(SessionState State, string Summary)> RestoreAsync(
        SessionEntity session, RestoreRequestDto request, RestorePointEntity point, Func<CancellationToken, Task<OpenedRestorePoint>> open, CancellationToken cancellationToken)
    {
        var targetConnection = request.TargetConnectionId ?? point.ConnectionId
            ?? throw new InvalidOperationException("No target pool selected.");
        var task = await tracker.AddTaskAsync(session.Id, point.VmNativeId, point.VmName, cancellationToken).ConfigureAwait(false);
        var log = new WarningTrackingLog(events.CreateLog(session.Id, task.Id, point.VmName));
        await tracker.UpdateTaskAsync(task.Id, t => { t.State = SessionState.Running; t.StartedUtc = time.GetUtcNow(); }, CancellationToken.None).ConfigureAwait(false);

        try
        {
            await using var opened = await open(cancellationToken).ConfigureAwait(false);
            var reader = opened.Reader;
            var manifest = reader.Manifest;
            await CheckKindAsync(manifest, point, targetConnection, cancellationToken).ConfigureAwait(false);
            var resume = request.ResumeWithMemory;
            if (resume)
            {
                await CheckResumeAsync(manifest, point, targetConnection, cancellationToken).ConfigureAwait(false);
                if (request.LeaveOutDisksNotBackedUp && manifest.ExcludedDisks.Count > 0)
                {
                    throw new InvalidOperationException($"The VM resumes with every disk it had at the backup: the disks not in the restore point ({string.Join(", ", manifest.ExcludedDisks.Select(d => d.Name))}) " +
                        "cannot be left out then. Create them empty, or restore without memory.");
                }
            }

            // A resume creates the VM from the snapshot with memory's own metadata: suspended, with the RAM image.
            var metadataBlob = resume ? manifest.MemoryMetadata! : manifest.Metadata ?? throw new InvalidDataException("The restore point has no VM metadata.");
            byte[] metadata;
            await using (var blob = await reader.OpenBlobAsync(metadataBlob, cancellationToken).ConfigureAwait(false))
            {
                using var memory = new MemoryStream();
                await blob.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
                metadata = memory.ToArray();
            }

            // A physical computer comes back as a new VM built from its facts.
            var computer = manifest.Source.Provider == HypervisorKind.Computers;
            var descriptor = computer ? Computers.MachineRestore.Descriptor(new VmMetadataBlob(metadataBlob.Format, metadata)) : null;
            if (descriptor is not null)
            {
                Computers.MachineRestore.WarnIncompleteFatVolumes(descriptor, log);
            }

            var originalLocation = request.Mode == RestoreModeDto.OriginalLocation && !computer;
            // A namespace's volumes go to the StorageClasses the restore maps them to; only a class chosen for a disk is fixed here.
            var storage = manifest.Kubernetes is not null
                ? manifest.Disks.Select(d => d.Key).Concat(manifest.FileTrees.Select(t => t.Key)).Distinct(StringComparer.Ordinal)
                    .ToDictionary(k => k, k => request.DiskStorage.GetValueOrDefault(k) ?? string.Empty)
                : DiskStorage(manifest, request.DiskStorage, originalLocation: request.Mode == RestoreModeDto.OriginalLocation);
            if (resume)
            {
                // The RAM image goes where it is chosen, else next to the first disk (the host that resumes must reach it).
                storage[manifest.Memory!.Key] = request.DiskStorage.GetValueOrDefault(manifest.Memory.Key)
                    ?? manifest.Disks.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => storage[d.Key]).FirstOrDefault(s => s.Length > 0) ?? string.Empty;
            }

            var machineSpec = descriptor is null ? null : Computers.MachineRestore.Spec(manifest, descriptor, request.Machine);
            var quickRollback = request.QuickRollback && request.Mode == RestoreModeDto.OriginalLocation;
            // The Secure Boot fallback (spec 2026-12-14-1553, E) needs the signer of the restore point's boot manager; a quick rollback keeps the VM's own UEFI variables.
            var bootManager = quickRollback ? null : await BootManagerProbe.ReadAsync(reader, cache, manifest, machineSpec, log, cancellationToken).ConfigureAwait(false);
            var plan = new VmRestorePlan
            {
                Mode = originalLocation ? RestoreMode.OriginalLocation : RestoreMode.AlternateLocation,
                LeaveOutExcludedDisks = request.LeaveOutDisksNotBackedUp && manifest.ExcludedDisks.Count > 0,
                Manifest = manifest,
                Metadata = new VmMetadataBlob(metadataBlob.Format, metadata),
                VmName = string.IsNullOrWhiteSpace(request.VmName) ? manifest.Vm.Name : request.VmName,
                TargetHostId = request.TargetHostId,
                QuickRollback = quickRollback,
                KeepSafetySnapshot = request.KeepSafetySnapshot,
                ConnectNics = request.ConnectNics,
                TargetFolderId = request.TargetFolderId,
                TargetResourcePoolId = request.TargetResourcePoolId,
                DiskStorage = storage,
                Resume = resume,
                NetworkMap = request.NetworkMap,
                RegenerateMacs = request.Mode == RestoreModeDto.AlternateLocation && request.RegenerateMacs,
                PowerOn = request.PowerOn,
                Machine = machineSpec,
                BootManager = bootManager,
                ReplaceExisting = request.ReplaceExisting,
                DeleteReplaced = request.DeleteReplaced,
                OriginalVmIds = originalLocation && manifest.Kubernetes is null ? await OriginalVmIdsAsync(targetConnection, point.VmNativeId, cancellationToken).ConfigureAwait(false) : [],
                SessionId = session.Id,
                Kubernetes = manifest.Kubernetes is { } space
                    ? new KubernetesRestoreOptions
                    {
                        TargetNamespace = string.IsNullOrWhiteSpace(request.Kubernetes?.TargetNamespace) ? space.Namespace : request.Kubernetes.TargetNamespace.Trim(),
                        ReplaceExisting = request.Kubernetes?.ReplaceExisting == true,
                        OnlyClaims = request.Kubernetes?.OnlyClaims,
                        ReplaceClaims = request.Kubernetes?.ReplaceClaims == true,
                        Objects = request.Kubernetes?.Objects,
                        ExactObjects = request.Kubernetes?.ExactObjects == true,
                        ClaimNames = request.Kubernetes?.ClaimNames ?? [],
                        StorageClassMap = request.Kubernetes?.StorageClassMap ?? [],
                        OtherCluster = await IsOtherClusterAsync(point, targetConnection, cancellationToken).ConfigureAwait(false),
                    }
                    : null,
            };

            if (plan.Machine is { } machine)
            {
                log.Info($"Restoring the computer {manifest.Vm.Name} from {manifest.CreatedUtc.ToLocalTime():g} as the new VM '{plan.VmName}' ({machine.Cpus} CPUs, " +
                         $"{BackupFormat(machine.MemoryBytes)} memory, {machine.Firmware.ToUpperInvariant()}{(machine.SecureBoot ? " with Secure Boot" : string.Empty)}, " +
                         $"{machine.Disks.Count} disk(s), {machine.Nics.Count} NIC(s)).");
            }
            else if (plan.Kubernetes is null)
            {
                log.Info($"Restoring {manifest.Vm.Name} from {manifest.CreatedUtc.ToLocalTime():g} to {(plan.Mode == RestoreMode.OriginalLocation ? "the original location" : "an alternate location")} as '{plan.VmName}'" +
                         (resume ? ", with its memory: it resumes where it was at the backup." : "."));
            }

            await using var hypervisor = await connections.OpenAsync(targetConnection, cancellationToken).ConfigureAwait(false);
            var ledger = new DbArtifactLedger(dbFactory, targetConnection, session.Id, null, time);
            await using var restore = await hypervisor.BeginRestoreAsync(plan, log, ledger, cancellationToken).ConfigureAwait(false);

            var validation = await restore.ValidateAsync(cancellationToken).ConfigureAwait(false);
            foreach (var warning in validation.Warnings)
            {
                log.Warning(warning);
            }

            if (!validation.Ok)
            {
                foreach (var error in validation.Errors)
                {
                    log.Error(error);
                }

                await FinishAsync(task.Id, SessionState.Failed, string.Join(" ", validation.Errors), 0).ConfigureAwait(false);
                return (SessionState.Failed, validation.Errors[0]);
            }

            var warnings = validation.Warnings.Count > 0;
            // Patches over the restored disk that hold Windows (the boot fixup of a computer).
            var patches = new Dictionary<string, IReadOnlyList<(long Offset, byte[] Data)>>(StringComparer.Ordinal);
            if (descriptor is not null && request.Machine?.ApplyBootFixups != false)
            {
                HypervisorKind targetKind;
                await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
                {
                    targetKind = await db.Connections.Where(c => c.Id == targetConnection).Select(c => c.Kind).FirstAsync(cancellationToken).ConfigureAwait(false);
                }

                if (await Computers.MachineRestore.BootFixupAsync(reader, cache, descriptor, targetKind == HypervisorKind.XenServer, log, cancellationToken).ConfigureAwait(false) is { } fixup)
                {
                    patches[fixup.DiskKey] = fixup.Patches;
                }
            }

            if (manifest.DomainController == true)
            {
                warnings |= DomainControllerNotes(manifest, plan, log);
            }

            warnings |= LeftOutDiskNotes(manifest, plan, log);

            // A namespace restore of selected objects restores only their volumes.
            var disks = manifest.Disks.Where(d => restore.RestoresDisk(d.Key)).ToList();

            // Volumes backed up file by file go into new volumes as files (see TreeVolumeCapacity).
            var trees = manifest.FileTrees.Where(t => restore.RestoresDisk(t.Key))
                .Select(t => (Tree: t, Capacity: TreeVolumeCapacity(manifest.Kubernetes?.Volumes.FirstOrDefault(v => v.TreeKey == t.Key)?.SizeBytes ?? 0, t.Stats.Bytes)))
                .ToList();
            var noun = plan.Kubernetes is null ? "Disk" : "Volume";
            var total = Math.Max(1, disks.Sum(d => d.CapacityBytes) + trees.Sum(t => t.Capacity) + (resume ? manifest.Memory!.CapacityBytes : 0));
            long done = 0;
            long transferred = 0;
            var transferStarted = time.GetUtcNow();
            var rate = new RateMeter();

            // Processed: disk bytes restored; Transferred (StoredBytes): bytes sent to the host. The current rate is the
            // network rate, as for backups.
            TransferMetricsDto Metrics(long bytes, long sent) => new()
            {
                TotalBytes = total,
                ProcessedBytes = bytes,
                ReadBytes = bytes,
                StoredBytes = sent,
                Seconds = Math.Round((time.GetUtcNow() - transferStarted).TotalSeconds, 3),
                CurrentBytesPerSecond = rate.Current,
            };
            // The metadata names each disk by its id at the backup: the VM's own disks, or for a resume the disks of the
            // snapshot with memory. Each of them maps to the restored disk.
            string MetadataId(string key, string sourceDiskId) => resume ? manifest.MemoryDiskIds![key] : sourceDiskId;
            var mapping = new Dictionary<string, string>();

            // The data path (spec 2026-11-27-1346): each disk is a flow on the same route.
            var dataPath = dataPaths.Get(session.Id);
            var restoreRoute = await DataPathRoutes.RestoreAsync(dbFactory, point.RepositoryId, targetConnection, cancellationToken).ConfigureAwait(false);

            async Task<string> RestoreImageAsync(RestoreDiskTarget target, string label)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var writer = await restore.CreateDiskAsync(target, cancellationToken).ConfigureAwait(false);
                using var flow = dataPath.Begin(restoreRoute);
                var start = done;
                var sentBefore = transferred;
                var lastUpdate = DateTimeOffset.MinValue;
                var progress = new Progress<long>(bytes =>
                {
                    flow.Report(bytes, writer.TransferredBytes);
                    log.Info($"{label}: {bytes * 100.0 / target.CapacityBytes:0}% restored", $"disk-{target.DiskKey}");
                    if (time.GetUtcNow() - lastUpdate > TimeSpan.FromSeconds(2))
                    {
                        lastUpdate = time.GetUtcNow();
                        var sent = sentBefore + writer.TransferredBytes;
                        rate.Sample(lastUpdate, sent);
                        var metrics = Metrics(start + bytes, sent);
                        _ = PushProgressAsync(task.Id, session.Id, Math.Round((start + bytes) * 100.0 / total, 1), start + bytes, metrics);
                    }
                });
                var read = target.CapacityBytes;
                if (writer is IFileLevelDiskWriter files)
                {
                    // A volume into a StorageClass without snapshots: its files, read from the image's file system. The data
                    // path counts the bytes of the files, not the size of the volume.
                    read = (await FileRestore.VolumeFileSender.SendAsync(reader, cache, target.DiskKey, files, log, progress, cancellationToken).ConfigureAwait(false)).Bytes;
                }
                else if (manifest.FileTrees.Any(t => t.Key == target.DiskKey))
                {
                    throw new InvalidOperationException($"{label} was backed up file by file: it goes back as files only.");
                }
                else
                {
                    IDiskImageSource image = await RestorePointDiskImage.OpenAsync(reader, target.DiskKey, cancellationToken).ConfigureAwait(false);
                    if (patches.TryGetValue(target.DiskKey, out var diskPatches))
                    {
                        image = new PatchedDiskImage(image, diskPatches);
                    }

                    await writer.WriteAsync(image, progress, cancellationToken).ConfigureAwait(false);
                }

                done += target.CapacityBytes;
                transferred += writer.TransferredBytes;
                flow.Report(read, writer.TransferredBytes);
                log.Info($"{label}: restored ({BackupFormat(target.CapacityBytes)}, {BackupFormat(writer.TransferredBytes)} transferred).", $"disk-{target.DiskKey}");
                return writer.DiskId;
            }

            foreach (var disk in disks)
            {
                mapping[MetadataId(disk.Key, disk.SourceDiskId)] = await RestoreImageAsync(
                    new RestoreDiskTarget(disk.Key, disk.SourceDiskId, disk.Name, disk.CapacityBytes, plan.DiskStorage[disk.Key]), $"{noun} {disk.Name}").ConfigureAwait(false);
            }

            foreach (var (tree, capacity) in trees)
            {
                var source = $"{manifest.Kubernetes!.Namespace}/{tree.Key}";
                mapping[source] = await RestoreImageAsync(new RestoreDiskTarget(tree.Key, source, tree.Name, capacity, plan.DiskStorage.GetValueOrDefault(tree.Key) ?? string.Empty), $"{noun} {tree.Name}")
                    .ConfigureAwait(false);
            }

            foreach (var disk in plan.LeaveOutExcludedDisks ? [] : manifest.ExcludedDisks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                mapping[MetadataId(disk.Key, disk.SourceDiskId)] = await restore.CreateEmptyDiskAsync(
                    new RestoreDiskTarget(disk.Key, disk.SourceDiskId, disk.Name, disk.CapacityBytes, plan.DiskStorage[disk.Key]), cancellationToken).ConfigureAwait(false);
                log.Info($"Disk {disk.Name}: created empty ({BackupFormat(disk.CapacityBytes)}); it was left out of the backup.", $"disk-{disk.Key}");
            }

            if (resume && manifest.Memory is { } ram)
            {
                mapping[ram.SourceDiskId] = await RestoreImageAsync(
                    new RestoreDiskTarget(ram.Key, ram.SourceDiskId, $"{plan.VmName} memory image", ram.CapacityBytes, plan.DiskStorage[ram.Key], MemoryImage: true),
                    "Memory image").ConfigureAwait(false);
            }

            var created = await restore.CreateVmAsync(mapping, cancellationToken).ConfigureAwait(false);
            if (manifest.DomainController == true)
            {
                warnings |= CheckGenerationId(manifest, created, plan.VmName, log);
            }

            var restored = await restore.CompleteAsync(cancellationToken).ConfigureAwait(false);
            warnings |= restored.Warnings is { Count: > 0 };
            if (restored.ReplacedVmId is { } replaced && replaced != restored.VmId)
            {
                warnings |= await FollowRestoredVmAsync(session.Id, point.VmName, targetConnection, replaced, restored, hypervisor as IVmDiskSource, log).ConfigureAwait(false);
            }

            if (plan.Kubernetes is null)
            {
                await RefreshInventoryAsync(targetConnection, log).ConfigureAwait(false);
            }

            var final = Metrics(done, transferred) with { CurrentBytesPerSecond = 0 };
            await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var pool = await db.Connections.Where(c => c.Id == targetConnection).Select(c => c.DisplayName).FirstOrDefaultAsync(CancellationToken.None).ConfigureAwait(false);
                metrics.RecordRestoredBytes(pool ?? targetConnection.ToString(), transferred);
            }

            log.Info(
                $"Restore finished: {(plan.Kubernetes is null ? $"VM '{restored.Name}' ({restored.VmId})" : $"namespace {restored.Name}")}, {VmBackupTask.Format(done)} restored in {MetricsText.Duration(final.Seconds)} " +
                $"({MetricsText.Rate(final.ProcessingRate)}), {VmBackupTask.Format(transferred)} transferred ({MetricsText.Rate(transferred / Math.Max(0.001, final.Seconds))}).");
            // Whatever was warned about on the way (a file that could not be put in place, a volume made ReadWriteOnce …).
            warnings |= log.Warned;
            await FinishAsync(task.Id, warnings ? SessionState.Warning : SessionState.Succeeded, null, done, final).ConfigureAwait(false);
            return (warnings ? SessionState.Warning : SessionState.Succeeded, plan.Kubernetes is null ? $"Restored as '{restored.Name}'." : $"Restored into namespace {restored.Name}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            log.Warning("Stopped by user; everything restored so far was removed.");
            await FinishAsync(task.Id, SessionState.Stopped, "Stopped", 0).ConfigureAwait(false);
            return (SessionState.Stopped, "Stopped by user.");
        }
        catch (Exception ex)
        {
            log.Error($"Restore failed: {ex.Message}");
            await FinishAsync(task.Id, SessionState.Failed, ex.Message, 0).ConfigureAwait(false);
            return (SessionState.Failed, ex.Message);
        }
    }

    /// <summary>
    /// A restore point goes back to the kind of platform it was backed up from: its VM metadata (XAPI export, vSphere
    /// configuration, Kubernetes objects) only means something there.
    /// </summary>
    private async Task CheckKindAsync(RestorePointManifest manifest, RestorePointEntity point, Guid targetConnection, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var target = await db.Connections.AsNoTracking().Where(c => c.Id == targetConnection).Select(c => new { c.Kind, c.DisplayName })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The target connection {targetConnection} no longer exists.");
        // A computer comes back as a VM on XCP-ng, vSphere or Hyper-V.
        if (target.Kind != manifest.Source.Provider && !(manifest.Source.Provider == HypervisorKind.Computers && target.Kind is HypervisorKind.XenServer or HypervisorKind.VSphere or HypervisorKind.HyperV))
        {
            throw new InvalidOperationException(
                $"The restore point of {point.VmName} from {manifest.CreatedUtc.ToLocalTime():g} was backed up from {ConnectionKinds.Platform(manifest.Source.Provider)}; " +
                $"it cannot be restored to '{target.DisplayName}', a {ConnectionKinds.Platform(target.Kind)} {ConnectionKinds.Noun(target.Kind)}. Choose a {ConnectionKinds.Platform(manifest.Source.Provider)} target.");
        }
    }

    /// <summary>
    /// A resume needs the RAM image, the snapshot with memory's metadata and its disk ids, the pool the VM was backed up in
    /// (its memory needs the same kind of CPUs), and no domain controller: XAPI keeps the snapshot's VM generation id, so
    /// Windows would continue the directory of the backup without noticing a restore (USN rollback).
    /// </summary>
    private async Task CheckResumeAsync(RestorePointManifest manifest, RestorePointEntity point, Guid targetConnection, CancellationToken cancellationToken)
    {
        // Only a pool can resume a snapshot with memory (VM.checkpoint).
        if (manifest.Source.Provider != HypervisorKind.XenServer)
        {
            throw new InvalidOperationException($"The restore point of {point.VmName} has no snapshot with memory to resume ({ConnectionKinds.Platform(manifest.Source.Provider)}): restore it without memory.");
        }

        var at = $"{point.VmName} from {manifest.CreatedUtc.ToLocalTime():g}";
        if (manifest.Memory is null || manifest.MemoryMetadata is null)
        {
            throw new InvalidOperationException($"The restore point of {at} has no memory image: it can only be booted from its disks.");
        }

        var missing = manifest.Disks.Select(d => d.Key).Concat(manifest.ExcludedDisks.Select(d => d.Key))
            .Where(k => manifest.MemoryDiskIds?.ContainsKey(k) != true).ToList();
        if (manifest.MemoryDiskIds is null || missing.Count > 0)
        {
            throw new InvalidOperationException(manifest.MemoryDiskIds is null
                ? $"The restore point of {at} was backed up with memory by a version that could not resume yet: it can only be booted from its disks. Back the VM up again to resume it."
                : $"The restore point of {at} does not name the disk(s) {string.Join(", ", missing)} in its snapshot with memory, so it cannot resume. Restore it without memory.");
        }

        // A restore point with memory has no guest details, so its agent and the VM's other restore points tell whether it is a DC.
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await DomainControllerEvidence.FindAsync(db, point, cancellationToken).ConfigureAwait(false) is { } evidence)
        {
            throw new InvalidOperationException($"{point.VmName} is a domain controller ({evidence}): resumed, it would continue its directory from the backup without Windows " +
                "noticing a restore (USN rollback). Restore it without memory: Windows then restores Active Directory non-authoritatively at its first start.");
        }

        if (point.ConnectionId != targetConnection)
        {
            var names = await db.Connections.Where(c => c.Id == targetConnection || c.Id == point.ConnectionId)
                .ToDictionaryAsync(c => c.Id, c => c.DisplayName, cancellationToken).ConfigureAwait(false);
            var source = point.ConnectionId is { } id ? $"'{names.GetValueOrDefault(id, id.ToString())}'" : "(unknown)";
            throw new InvalidOperationException($"{point.VmName} resumes only in the pool it was backed up in ({source}), not in '{names.GetValueOrDefault(targetConnection, targetConnection.ToString())}': " +
                "its memory needs the same kind of CPUs. Restore it to that pool, or without memory.");
        }
    }

    /// <summary>
    /// What a restore of a VM with disks the restore point does not contain means for the VM; true when a warning was logged.
    /// </summary>
    private static bool LeftOutDiskNotes(RestorePointManifest manifest, VmRestorePlan plan, IOperationLog log)
    {
        if (manifest.ExcludedDisks.Count == 0 || plan.Kubernetes is not null)
        {
            return false;
        }

        var warned = false;
        var names = string.Join(", ", manifest.ExcludedDisks.Select(d => d.Name));
        log.Info(plan.LeaveOutExcludedDisks
            ? $"The disk(s) {names} are not in the restore point and are left out of the restored VM."
            : $"The disk(s) {names} are not in the restore point: the restored VM gets them empty.");
        if (manifest.ExcludedDisks.FirstOrDefault(d => d.Bootable) is { } boot)
        {
            warned = true;
            log.Warning($"The restore point does not contain {boot.Name}, the disk {manifest.Vm.Name} boots from: the restored VM does not start.");
        }

        if (plan.Mode == RestoreMode.OriginalLocation && plan.ReplaceExisting)
        {
            warned = true;
            log.Warning($"The disk(s) {names} are not in the restore point: their data is only on the VM this restore replaces" +
                        (plan.DeleteReplaced ? ", which it deletes afterwards." : " (kept, renamed and shut down)."));
        }

        if (plan.LeaveOutExcludedDisks && manifest.Vm.OsName?.Contains("Windows", StringComparison.OrdinalIgnoreCase) != true)
        {
            log.Info("A Linux VM that mounts the disks left out at boot needs \"nofail\" for them in /etc/fstab, or it stops at boot.");
        }

        return warned;
    }

    /// <summary>
    /// The ids the backed-up VM had at the original location, oldest first: its own, then each VM that replaced it at an
    /// earlier restore there. The restore treats the last one that still exists as the original.
    /// </summary>
    private async Task<IReadOnlyList<string>> OriginalVmIdsAsync(Guid connectionId, string vmId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<string> { vmId };
        while (ids.Count < 100)
        {
            var current = ids[^1];
            var next = await db.VmReplacements.Where(r => r.ConnectionId == connectionId && r.ReplacedVmId == current)
                .OrderByDescending(r => r.CreatedUtc).Select(r => r.VmId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (next is null || ids.Contains(next))
            {
                break;
            }

            ids.Add(next);
        }

        return ids;
    }

    /// <summary>
    /// A restore to the original location that replaced a VM got a new VM id (the original still held the old one). The
    /// catalog records the replacement, for restores of older restore points to the original location, and the replaced
    /// VM's jobs back up the restored one: otherwise their next run backs up the renamed original (lab check H13). The
    /// restored VM starts a new chain, so its first backup is a full one.
    /// </summary>
    /// <param name="disks">The platform's disks, to point the disks a job leaves out to the restored VM's; null: the platform cannot list them.</param>
    /// <returns>True when the catalog could not be changed (a warning was logged).</returns>
    /// <summary>
    /// The restored VM shows in the inventory right away, and a guest agent in it belongs to it: a restore to the original
    /// location keeps the BIOS UUID, and until the inventory knows the restored VM, the agent is matched to the replaced one,
    /// so guest processing of the restored VM finds no agent.
    /// </summary>
    private async Task RefreshInventoryAsync(Guid connectionId, IOperationLog log)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        if (await Api.InfrastructureEndpoints.TryRefreshInventoryAsync(connectionId, db, connections, time, CancellationToken.None).ConfigureAwait(false) is { } error)
        {
            log.Info($"{error} The restored VM shows in the inventory after the next rescan.");
        }
    }

    private async Task<bool> FollowRestoredVmAsync(
        Guid sessionId, string vmName, Guid connectionId, string replacedVmId, RestoredVm restored, IVmDiskSource? disks, IOperationLog log)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            db.VmReplacements.Add(new VmReplacementEntity
            {
                ConnectionId = connectionId, ReplacedVmId = replacedVmId, VmId = restored.VmId, CreatedUtc = time.GetUtcNow(), SessionId = sessionId,
            });
            var members = await db.JobObjects.Where(o => o.NativeId == replacedVmId)
                .Join(db.Jobs.Where(j => j.ConnectionId == connectionId), o => o.JobId, j => j.Id, (o, j) => new { Member = o, Job = j.Name })
                .ToListAsync(CancellationToken.None).ConfigureAwait(false);
            var jobIds = members.Select(m => m.Member.JobId).ToList();
            var already = await db.JobObjects.Where(o => jobIds.Contains(o.JobId) && o.NativeId == restored.VmId).Select(o => o.JobId)
                .ToListAsync(CancellationToken.None).ConfigureAwait(false);
            var warned = false;
            IReadOnlyList<VmDiskInfo>? restoredDisks = null;
            foreach (var member in members)
            {
                if (already.Contains(member.Member.JobId))
                {
                    db.JobObjects.Remove(member.Member);
                    if (member.Member.Settings.ToDto() is not null)
                    {
                        log.Info($"Job '{member.Job}' has the restored VM '{restored.Name}' already: it keeps that VM's settings; those of the replaced VM in the job are dropped.");
                    }

                    continue;
                }

                member.Member.NativeId = restored.VmId;
                member.Member.CachedName = restored.Name;
                if (member.Member.Settings is { Disks: DiskSelection.Exclude, ExcludedDisks: { Count: > 0 } excluded })
                {
                    // The restored VM's disks have new ids: the job finds the ones it leaves out by their slot.
                    restoredDisks ??= await RestoredDisksAsync().ConfigureAwait(false);
                    var moved = excluded.Select(d => restoredDisks.FirstOrDefault(r => r.Key == d.Key) is { } now ? d with { SourceDiskId = now.SourceDiskId, Name = now.Name, CapacityBytes = now.CapacityBytes } : d).ToList();
                    var lost = excluded.Where(d => restoredDisks.All(r => r.Key != d.Key)).Select(d => $"{d.Name} ({d.Key})").ToList();
                    member.Member.Settings.ExcludedDisks = moved;
                    if (lost.Count > 0)
                    {
                        warned = true;
                        log.Warning($"Job '{member.Job}' leaves out the disk(s) {string.Join(", ", lost)} of the VM, which the restored VM '{restored.Name}' does not have in the same slot: " +
                                    "its next backup reads all disks. Choose the disks to leave out again in the job's settings of the VM.");
                    }
                }
            }

            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (var job in members.Select(m => m.Job).Order(StringComparer.OrdinalIgnoreCase))
            {
                log.Info($"Job '{job}' now backs up the restored VM '{restored.Name}' ({restored.VmId}) instead of the replaced one ({replacedVmId}); its next run is a full backup.");
            }

            return warned;

            async Task<IReadOnlyList<VmDiskInfo>> RestoredDisksAsync()
            {
                try
                {
                    return disks is null ? [] : await disks.GetVmDisksAsync(restored.VmId, CancellationToken.None).ConfigureAwait(false) ?? [];
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.Warning($"The disks of the restored VM '{restored.Name}' could not be read ({ex.Message}).");
                    return [];
                }
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
        {
            log.Warning($"The catalog could not record that '{restored.Name}' ({restored.VmId}) replaced {vmName} ({replacedVmId}): {ex.Message}. Its jobs still name the replaced VM: replace it with the restored one in each job by hand. A later restore of an older restore point to the original location would replace the renamed VM, not this one.");
            return true;
        }
    }

    private async Task PushProgressAsync(Guid taskId, Guid sessionId, double progress, long bytes, TransferMetricsDto metrics)
    {
        try
        {
            await tracker.UpdateTaskAsync(taskId, t => { t.Progress = progress; t.TransferredBytes = bytes; t.Metrics = metrics; }).ConfigureAwait(false);
            await tracker.RollUpAsync(sessionId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
        {
            // Progress is informational; the final state is written when the restore ends.
        }
    }

    private Task FinishAsync(Guid taskId, SessionState state, string? error, long bytes, TransferMetricsDto? metrics = null) =>
        tracker.UpdateTaskAsync(taskId, t =>
        {
            t.State = state;
            t.Error = error;
            t.EndedUtc = time.GetUtcNow();
            if (t.Metrics is { } running)
            {
                t.Metrics = running with { CurrentBytesPerSecond = 0 };
            }

            if (state is SessionState.Succeeded or SessionState.Warning)
            {
                t.Progress = 100;
                t.TransferredBytes = bytes;
                t.Metrics = metrics ?? t.Metrics;
            }
        }, CancellationToken.None);

    private static string BackupFormat(long bytes) => VmBackupTask.Format(bytes);

    /// <summary>
    /// The size of the new volume a file tree goes into: the PVC's, unless its files need more (an NFS PV's capacity often
    /// says little about what is on it) — then the files plus an eighth and 256 MiB for the file system's own needs, in whole GiB.
    /// </summary>
    internal static long TreeVolumeCapacity(long requested, long fileBytes)
    {
        const long GiB = 1L << 30;
        var needed = fileBytes + (fileBytes / 8) + (256L << 20);
        return requested >= needed ? requested : (needed + GiB - 1) / GiB * GiB;
    }

    /// <summary>
    /// A domain controller's VM comes back with a new VM generation id, so Windows restores AD non-authoritatively at its
    /// first start. A copy beside the original (another location) would meet it on the network with the same name and
    /// addresses: a warning if it is powered on.
    /// </summary>
    private static bool DomainControllerNotes(RestorePointManifest manifest, VmRestorePlan plan, IOperationLog log)
    {
        var domain = string.IsNullOrEmpty(manifest.AdDomain) ? "its domain" : $"domain {manifest.AdDomain}";
        log.Info($"{manifest.Vm.Name} was a domain controller of {domain}. At its first start Windows restores Active Directory non-authoritatively: " +
            "it takes a new invocation id, drops its RID pool and replicates the newer changes from the other domain controllers. Single objects come back without a VM restore under Restore → Active Directory objects.");
        if (plan.Mode != RestoreMode.OriginalLocation && plan.PowerOn)
        {
            log.Warning($"'{plan.VmName}' is a copy of the domain controller {manifest.Vm.Name} and is powered on: if the original still runs, both have the same computer name, " +
                "addresses and computer account in the network. Connect the copy only to an isolated network.");
            return true;
        }

        return false;
    }

    /// <summary>Without a new VM generation id Windows cannot tell that the DC was restored (risk of a USN rollback).</summary>
    /// <param name="name">The restored VM's name (<paramref name="created"/> still has the backed-up one).</param>
    private static bool CheckGenerationId(RestorePointManifest manifest, RestoredVm created, string name, IOperationLog log)
    {
        var before = manifest.Vm.GenerationId;
        if (!VmGenerationIds.IsSet(created.GenerationId))
        {
            var cause = VmGenerationIds.IsSet(before) ? string.Empty
                : $" The backed-up VM {manifest.Vm.Name} had none either (created from a template without one), so the hypervisor gives none to its copies.";
            log.Warning($"The restored VM '{name}' ({created.VmId}) has no VM generation id, so Windows cannot tell that this domain controller was restored " +
                $"(risk of a USN rollback).{cause} Start it without network and follow \"Restoring a whole domain controller\" in the admin guide before connecting it.");
            return true;
        }

        if (before is not null && string.Equals(before, created.GenerationId, StringComparison.Ordinal))
        {
            log.Warning($"The restored VM '{name}' ({created.VmId}) kept the VM generation id of the backup ({before}), so Windows cannot tell that this domain controller was restored " +
                "(risk of a USN rollback). Start it without network and follow \"Restoring a whole domain controller\" in the admin guide before connecting it.");
            return true;
        }

        log.Info($"The restored VM '{name}' has a new VM generation id ({created.GenerationId}{(before is null ? string.Empty : $", backup: {before}")}).");
        return false;
    }

    /// <summary>
    /// Target storage per disk: the chosen one, else the original storage. Disks that were left out of the backup are
    /// created empty: on the storage chosen for them, else on their original storage (restore to the original location),
    /// else next to the first restored disk (another location: where the user put the VM).
    /// </summary>
    /// <summary>Whether the target connection is another cluster than the restore point's (by the cluster's platform id: one cluster may be added twice).</summary>
    private async Task<bool> IsOtherClusterAsync(RestorePointEntity point, Guid targetConnection, CancellationToken cancellationToken)
    {
        if (targetConnection == point.ConnectionId)
        {
            return false;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var platform = await db.Connections.AsNoTracking().Where(c => c.Id == targetConnection).Select(c => c.PlatformId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return platform is null || !string.Equals(platform, point.PlatformId, StringComparison.Ordinal);
    }

    internal static Dictionary<string, string> DiskStorage(RestorePointManifest manifest, IReadOnlyDictionary<string, string> chosen, bool originalLocation)
    {
        var storage = manifest.Disks.ToDictionary(d => d.Key, d => chosen.GetValueOrDefault(d.Key) ?? d.StorageId ?? string.Empty);
        var first = manifest.Disks.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => storage[d.Key]).FirstOrDefault(s => s.Length > 0);
        foreach (var disk in manifest.ExcludedDisks)
        {
            storage[disk.Key] = chosen.GetValueOrDefault(disk.Key) ?? (originalLocation ? disk.StorageId : null) ?? first ?? string.Empty;
        }

        return storage;
    }
}

/// <param name="ConvertToPacks">Switch a format 1 repository to pack files before the garbage collection.</param>
/// <param name="PackTargetSize">Size of the packs, in bytes.</param>
/// <param name="DeletePoints">Restore points to delete before the garbage collection (whole backups the user deleted, spec 2026-12-15-1848).</param>
/// <param name="DeleteSqlBackups">SQL Server backups to delete with them (those no job keeps any more).</param>
public sealed record MaintenanceRequest(bool ConvertToPacks, long PackTargetSize, IReadOnlyList<Guid>? DeletePoints = null, IReadOnlyList<Guid>? DeleteSqlBackups = null)
{
    /// <summary>A waiting session's request with another one added: converting if either converts, all backups of both.</summary>
    public static MaintenanceRequest Merge(MaintenanceRequest? waiting, MaintenanceRequest added)
    {
        if (waiting is null)
        {
            return added;
        }

        var points = (waiting.DeletePoints ?? []).Concat(added.DeletePoints ?? []).Distinct().ToList();
        var sqlBackups = (waiting.DeleteSqlBackups ?? []).Concat(added.DeleteSqlBackups ?? []).Distinct().ToList();
        return new MaintenanceRequest(
            waiting.ConvertToPacks || added.ConvertToPacks,
            added.ConvertToPacks ? added.PackTargetSize : waiting.PackTargetSize,
            points.Count > 0 ? points : null,
            sqlBackups.Count > 0 ? sqlBackups : null);
    }

    /// <summary>The name of the session that runs it.</summary>
    public string SessionName(string repositoryName) =>
        Describe(DeletePoints?.Count ?? 0, DeleteSqlBackups?.Count ?? 0) is { } deletes ? $"Delete {deletes} from {repositoryName}"
        : ConvertToPacks ? $"Convert {repositoryName} to pack files"
        : $"Maintenance {repositoryName}";

    /// <summary>"3 restore point(s) and 12 SQL Server backup(s)"; null for none.</summary>
    public static string? Describe(int restorePoints, int sqlBackups)
    {
        var what = new List<string>();
        if (restorePoints > 0)
        {
            what.Add($"{restorePoints} restore point(s)");
        }

        if (sqlBackups > 0)
        {
            what.Add($"{sqlBackups} SQL Server backup(s)");
        }

        return what.Count > 0 ? string.Join(" and ", what) : null;
    }

    /// <summary>
    /// Makes what it was to delete available again when its session ends before it got to them (stopped while waiting);
    /// returns the summary's note on them, or null.
    /// </summary>
    internal async Task<string?> ReleaseAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var (points, sqlBackups) = await CatalogDeletes.UnmarkAsync(db, DeletePoints ?? [], DeleteSqlBackups ?? [], cancellationToken).ConfigureAwait(false);
        return Describe(points, sqlBackups) is { } released ? $"{released} not deleted, available again" : null;
    }
}

/// <summary>
/// Garbage collection of a repository (after retention or on demand); in a repository with pack files also the
/// packing of loose chunks left from format 1, in runs of limited length.
/// </summary>
public sealed class MaintenanceSessionRunner(
    RepositoryManager repositories,
    ConnectionManager connections,
    SessionEventWriter events,
    SessionQueue queue,
    IDbContextFactory<AppDbContext> dbFactory,
    Microsoft.Extensions.Options.IOptions<EngineOptions> options,
    Telemetry.BackupMetrics metrics,
    TimeProvider time,
    IHostApplicationLifetime lifetime)
{
    /// <summary>How the summary of a maintenance run starts that waited for interrupted copies.</summary>
    public const string HeldForCopies = "Garbage collection waits:";

    public async Task<(SessionState State, string Summary)> RunAsync(SessionEntity session, CancellationToken cancellationToken)
    {
        var log = new WarningTrackingLog(events.CreateLog(session.Id, null));
        var repositoryId = session.RepositoryId ?? throw new InvalidOperationException("No repository.");
        var request = session.Parameters is { Length: > 0 } json ? JsonSerializer.Deserialize<MaintenanceRequest>(json) : null;
        var parts = new List<string>();

        // The backups to delete were marked for this session; what it does not get to is made available again when it
        // is stopped or fails. When the service stops they stay marked: its next start finishes deleting them.
        var pending = new PendingDeletes([.. request?.DeletePoints ?? []], [.. request?.DeleteSqlBackups ?? []]);
        try
        {
            if (request?.DeletePoints is { Count: > 0 } deletes)
            {
                parts.Add(await DeletePointsAsync(deletes, pending.RestorePoints, log, cancellationToken).ConfigureAwait(false));
            }

            if (request?.DeleteSqlBackups is { Count: > 0 } sqlDeletes && !cancellationToken.IsCancellationRequested)
            {
                parts.Add(await DeleteSqlBackupsAsync(sqlDeletes, pending.SqlBackups, log, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped while it read what to delete; handled below.
        }
        catch (Exception) when (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            await ReleaseAsync(pending, log).ConfigureAwait(false);
            throw;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (await ReleaseAsync(pending, log).ConfigureAwait(false) is { } released)
            {
                parts.Add(released);
            }

            return (SessionState.Stopped, parts.Count == 0 ? "Stopped." : $"Stopped. {string.Join("; ", parts)}.");
        }

        if (await HeldForCopiesAsync(repositoryId, session.TriggeredBy == "User", log, cancellationToken).ConfigureAwait(false) is { } postponed)
        {
            // The summary starts with the wait: a copy that ends queues the collection again by it.
            return (log.Warned ? SessionState.Warning : SessionState.Succeeded, parts.Count == 0 ? postponed : $"{postponed} {string.Join("; ", parts)}.");
        }

        var repository = await repositories.GetAsync(repositoryId, cancellationToken).ConfigureAwait(false);
        var local = repository as IRepositoryMaintenance;
        var where = repository.Info.Location;

        if (request is { ConvertToPacks: true } && local is { FormatVersion: 1 })
        {
            log.Info(
                $"Converting '{where}' to pack files of {VmBackupTask.Format(request.PackTargetSize)}. New chunks go into packs from now on; " +
                "the existing ones are packed below. Versions of backdafuckup older than this one can no longer open the repository.");
            await local.UpgradeToPacksAsync(request.PackTargetSize, cancellationToken).ConfigureAwait(false);
            parts.Add("converted to pack files");
        }

        log.Info("Removing data that is no longer referenced by any restore point.");
        var progress = new Progress<string>(message => log.Info(message, "gc"));
        var result = await repository.CollectGarbageAsync(progress, cancellationToken).ConfigureAwait(false);
        foreach (var note in result.Notes ?? [])
        {
            log.Info(note);
        }

        foreach (var warning in result.Warnings ?? [])
        {
            log.Warning(warning);
        }

        var gc = $"{result.DeletedChunks} unreferenced chunk(s) removed, {VmBackupTask.Format(result.FreedBytes)} freed";
        if (result.PacksDeleted > 0 || result.BytesRepacked > 0)
        {
            gc += $" ({result.PacksDeleted} pack(s) deleted, {VmBackupTask.Format(result.BytesRepacked)} of chunks still in use repacked)";
        }

        log.Info(gc + ".", "gc");
        parts.Add(gc);
        var repositoryName = await RepositoryNameAsync(repositoryId, cancellationToken).ConfigureAwait(false);
        metrics.RecordPacks(repositoryName, result.BytesRepacked, 0);

        if (local is { FormatVersion: 2, LooseChunksMayExist: true })
        {
            var max = options.Value.PackLooseMaxDuration;
            log.Info($"Packing the loose chunks in '{where}' that restore points and SQL backups use, newest first (at most {max.TotalHours:0.#} h in this run).");
            var packing = await local.PackLooseChunksAsync(max, new Progress<string>(message => log.Info(message, "pack")), cancellationToken).ConfigureAwait(false);
            metrics.RecordPacks(repositoryName, 0, packing.Packed);
            var text = $"{packing.Packed} loose chunk(s) packed";
            if (packing.RemovedDuplicates > 0)
            {
                text += $", {packing.RemovedDuplicates} loose copies of packed chunks removed";
            }

            if (packing.KeptDamaged > 0)
            {
                log.Warning($"{packing.KeptDamaged} loose chunk file(s) in '{where}' could not be read and stay where they are. Verify the restore points to see which are affected.");
            }

            if (!packing.Finished)
            {
                log.Info($"{text}. Not finished in this run; the next maintenance run continues, it is queued now.");
                await queue.EnqueueMaintenanceAsync(repositoryId, repositoryName, "Packing continues", CancellationToken.None).ConfigureAwait(false);
            }
            else if (packing.LooseChunksRemain)
            {
                log.Info($"{text}. The loose files left are not referenced; the next garbage collection removes them.");
            }
            else
            {
                log.Info($"{text}. '{where}' has no loose chunks any more.");
            }

            parts.Add(text);
        }

        var summary = string.Join("; ", parts) + ".";
        return (log.Warned ? SessionState.Warning : SessionState.Succeeded, summary);
    }

    /// <summary>
    /// Deletes the restore points the user chose (whole backups of a repository), before the garbage collection frees
    /// their data. One an instant recovery runs from, one that is immutable, pinned by a running session or unreachable
    /// is kept (available again) and named with the reason.
    /// </summary>
    private async Task<string> DeletePointsAsync(IReadOnlyList<Guid> ids, HashSet<Guid> pending, IOperationLog log, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var points = await db.RestorePoints.Include(r => r.Disks).Where(r => ids.Contains(r.Id)).OrderBy(r => r.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        var inUse = await InstantRecovery.InstantRecoveryCatalog.RestorePointsInUseAsync(db, cancellationToken).ConfigureAwait(false);
        log.Info($"Deleting {ids.Count} restore point(s) chosen in the console, then removing the data no other restore point uses.");
        if (points.Count < ids.Count)
        {
            log.Info($"{ids.Count - points.Count} of them were deleted meanwhile.");
        }

        var (deleted, kept) = (0, 0);
        foreach (var point in points)
        {
            // A stop comes between two restore points: one begun is deleted to the end.
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            pending.Remove(point.Id);
            var what = $"{point.VmName} from {point.CreatedUtc.ToLocalTime():g} ({point.JobName})";
            var reason = inUse.Contains(point.Id) ? "an instant recovery runs from it; stop or migrate it first."
                : point.ImmutableUntilUtc is { } until && until > time.GetUtcNow() ? $"it is immutable until {until:yyyy-MM-dd HH:mm} UTC (S3 Object Lock of its repository)."
                : null;
            if (reason is null)
            {
                var outcome = await RestorePointDeletion.DeleteAsync(db, repositories, connections, point, CancellationToken.None).ConfigureAwait(false);
                if (outcome.Result == RestorePointDeletion.Result.Deleted)
                {
                    deleted++;
                    log.Info($"Deleted the restore point of {what}.");
                    continue;
                }

                reason = outcome.Reason ?? "it could not be deleted.";
            }
            else
            {
                await CatalogDeletes.UnmarkRestorePointAsync(db, point.Id, CancellationToken.None).ConfigureAwait(false);
            }

            kept++;
            log.Warning($"Kept the restore point of {what}: {char.ToLowerInvariant(reason[0])}{reason[1..]}");
        }

        return kept == 0 ? $"{deleted} restore point(s) deleted" : $"{deleted} restore point(s) deleted, {kept} kept (see the log)";
    }

    /// <summary>
    /// Deletes the SQL Server backups the user chose with them (those no job keeps any more), one log line per VM and
    /// instance. One that is immutable, read by a running restore or unreachable is kept (available again) and named.
    /// </summary>
    private async Task<string> DeleteSqlBackupsAsync(IReadOnlyList<Guid> ids, HashSet<Guid> pending, IOperationLog log, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var backups = await db.SqlBackups.Where(b => ids.Contains(b.Id)).OrderBy(b => b.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        log.Info($"Deleting {ids.Count} SQL Server backup(s) that no job keeps any more, chosen in the console.");
        if (backups.Count < ids.Count)
        {
            log.Info($"{ids.Count - backups.Count} of them were deleted meanwhile.");
        }

        var kept = 0;
        var deleted = new Dictionary<(string Vm, string Instance), (int Count, DateTimeOffset Oldest, DateTimeOffset Newest)>();
        foreach (var backup in backups)
        {
            // A stop comes between two backups: one begun is deleted to the end.
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            pending.Remove(backup.Id);
            var reason = await DeleteSqlBackupAsync(db, backup, CancellationToken.None).ConfigureAwait(false);
            if (reason is null)
            {
                var key = (backup.VmName, backup.Instance);
                deleted[key] = deleted.TryGetValue(key, out var so) ? (so.Count + 1, so.Oldest, backup.CreatedUtc) : (1, backup.CreatedUtc, backup.CreatedUtc);
                continue;
            }

            kept++;
            log.Warning($"Kept the SQL Server backup of {backup.VmName} ({backup.Instance}) from {backup.CreatedUtc.ToLocalTime():g}: {reason}");
        }

        foreach (var ((vm, instance), (count, oldest, newest)) in deleted.OrderBy(d => d.Key.Vm, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Key.Instance, StringComparer.OrdinalIgnoreCase))
        {
            log.Info($"Deleted {count} SQL Server backup(s) of {vm} ({instance}) from {oldest.ToLocalTime():g} to {newest.ToLocalTime():g}.");
        }

        var total = deleted.Values.Sum(d => d.Count);
        return kept == 0 ? $"{total} SQL Server backup(s) deleted" : $"{total} SQL Server backup(s) deleted, {kept} kept (see the log)";
    }

    /// <summary>Deletes one SQL Server backup from its repository and the catalog; returns why it stays, or null.</summary>
    private async Task<string?> DeleteSqlBackupAsync(AppDbContext db, SqlBackupEntity backup, CancellationToken cancellationToken)
    {
        // An available backup is marked first (compare-and-set, so a scale-out move cannot switch it); one marked by the start is deleted as it is.
        var repositoryId = backup.RepositoryId;
        if (backup.State == SqlBackupState.Available)
        {
            if (await CatalogDeletes.MarkSqlBackupAsync(db, backup.Id, cancellationToken).ConfigureAwait(false) is not { } marked)
            {
                return "it is being moved or deleted right now.";
            }

            repositoryId = marked;
        }

        if (backup.ImmutableUntilUtc is { } until && until > time.GetUtcNow())
        {
            await CatalogDeletes.UnmarkSqlBackupAsync(db, backup.Id, cancellationToken).ConfigureAwait(false);
            return $"it is immutable until {until:yyyy-MM-dd HH:mm} UTC (S3 Object Lock of its repository).";
        }

        try
        {
            var repository = await repositories.GetAsync(repositoryId, cancellationToken).ConfigureAwait(false);
            await repository.DeleteSqlBackupAsync(backup.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqlBackupPinnedException or ImmutableObjectException or IOException or UnauthorizedAccessException)
        {
            await CatalogDeletes.UnmarkSqlBackupAsync(db, backup.Id, cancellationToken).ConfigureAwait(false);
            return ex is SqlBackupPinnedException ? "a restore reads it right now." : $"it could not be deleted: {ex.Message}";
        }

        db.SqlBackups.Remove(backup);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>The restore points and SQL Server backups a deletion has not begun yet.</summary>
    private sealed record PendingDeletes(HashSet<Guid> RestorePoints, HashSet<Guid> SqlBackups);

    /// <summary>
    /// After a stop or a failure: what the session did not get to is available again (the one it was deleting when it
    /// failed stays marked; the next start of the service finishes it). Returns the summary's note, or null.
    /// </summary>
    private async Task<string?> ReleaseAsync(PendingDeletes pending, IOperationLog log)
    {
        if (pending.RestorePoints.Count == 0 && pending.SqlBackups.Count == 0)
        {
            return null;
        }

        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            log.Info($"The backup service stops; the {MaintenanceRequest.Describe(pending.RestorePoints.Count, pending.SqlBackups.Count)} not deleted yet stay marked and are deleted when it starts again.");
            return null;
        }

        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        var (points, sqlBackups) = await CatalogDeletes.UnmarkAsync(db, pending.RestorePoints, pending.SqlBackups, CancellationToken.None).ConfigureAwait(false);
        if (MaintenanceRequest.Describe(points, sqlBackups) is not { } released)
        {
            return null;
        }

        log.Info($"{released} not deleted yet are available again.");
        return $"{released} not deleted, available again";
    }

    private async Task<string> RepositoryNameAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Repositories.Where(r => r.Id == repositoryId).Select(r => r.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? repositoryId.ToString();
    }

    /// <summary>
    /// Copies into this repository that were interrupted (a window ended, a restart) continue with their next run and
    /// reuse what arrived; garbage collection would remove that, since no restore point refers to it yet. Automatic
    /// collection waits for them (up to <see cref="EngineOptions.CopyResumeHold"/>); one started by hand runs and says so.
    /// Returns the summary when it waits.
    /// </summary>
    private async Task<string?> HeldForCopiesAsync(Guid repositoryId, bool byHand, IOperationLog log, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var since = time.GetUtcNow() - options.Value.CopyResumeHold;
        var held = await db.CopyJobItems.AsNoTracking()
            .Where(i => i.TargetRepositoryId == repositoryId && i.State == CopyItemState.Interrupted && i.UpdatedUtc > since)
            .Join(db.CopyJobs, i => i.CopyJobId, j => j.Id, (i, j) => new { j.Name, i.Bytes, i.UpdatedUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (held.Count == 0)
        {
            return null;
        }

        var jobs = string.Join(", ", held.Select(h => h.Name).Distinct());
        if (byHand)
        {
            log.Warning($"{held.Count} interrupted copy(ies) of {jobs} continue into this repository; what arrived of them is removed now and sent again.");
            return null;
        }

        var until = held.Max(h => h.UpdatedUtc) + options.Value.CopyResumeHold;
        var summary = $"{HeldForCopies} {held.Count} interrupted copy(ies) of {jobs} continue into this repository, and what arrived of them would be removed. It runs when they are done, or with the next maintenance after {until.ToLocalTime():g}.";
        log.Info(summary);
        return summary;
    }
}

/// <summary>An opened restore point and what keeps it (a pin against retention), released together.</summary>
internal sealed class OpenedRestorePoint(IRestorePointReader reader, IDisposable? keep) : IAsyncDisposable
{
    public IRestorePointReader Reader => reader;

    public async ValueTask DisposeAsync()
    {
        await reader.DisposeAsync().ConfigureAwait(false);
        keep?.Dispose();
    }
}
