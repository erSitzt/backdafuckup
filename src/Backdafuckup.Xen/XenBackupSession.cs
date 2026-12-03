using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json.Nodes;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Nbd;
using Backdafuckup.Core.Tls;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Xen;

/// <summary>
/// Backup of one VM: crash-consistent snapshot, CBT queries, NBD readers, and on commit conversion of the
/// snapshot disks to change-tracking metadata (VDI.data_destroy) for the next incremental backup.
/// </summary>
internal sealed class XenBackupSession : IVmBackupSession, Backdafuckup.Core.Arrays.IArraySnapshotFacts
{
    private readonly XenHypervisorSession _owner;
    private readonly XapiSession _xapi;
    private readonly IOperationLog _log;
    private readonly IArtifactLedger _ledger;
    private readonly Dictionary<string, DiskState> _disks;
    private readonly string _snapshotRef;
    private readonly Guid _snapshotArtifact;
    private readonly IBackupTelemetry? _telemetry;
    private NbdOverview? _nbdOverview;
    private int _cbtBreakLogged;
    private bool _committed;
    private bool _commitDeferred;

    /// <summary>The snapshot VM is gone and its disks reduced to CBT metadata before the disks were read (from an array snapshot).</summary>
    private bool _released;

    /// <summary>Disks already reduced to CBT metadata by an early release.</summary>
    private readonly HashSet<string> _metadataOnly = new(StringComparer.Ordinal);
    private bool _disposed;

    private XenBackupSession(
        XenHypervisorSession owner,
        XapiSession xapi,
        IOperationLog log,
        IArtifactLedger ledger,
        VmDescriptor vm,
        string snapshotRef,
        string snapshotUuid,
        Guid snapshotArtifact,
        Dictionary<string, DiskState> disks,
        VmMetadataBlob metadata,
        IBackupTelemetry? telemetry)
    {
        _owner = owner;
        _telemetry = telemetry;
        _xapi = xapi;
        _log = log;
        _ledger = ledger;
        Vm = vm;
        _snapshotRef = snapshotRef;
        SnapshotId = snapshotUuid;
        _snapshotArtifact = snapshotArtifact;
        _disks = disks;
        Metadata = metadata;
        Disks = disks.Values.Where(d => !d.Discard).Select(d => d.Disk).OrderBy(d => d.Key, StringComparer.Ordinal).ToList();
    }

    public VmDescriptor Vm { get; }

    public IReadOnlyList<SnapshotDisk> Disks { get; }

    public VmMetadataBlob Metadata { get; }

    public string SnapshotId { get; }

    public IReadOnlyDictionary<string, string> MemoryDiskIds { get; private init; } = new Dictionary<string, string>();

    public static async Task<XenBackupSession> CreateAsync(
        XenHypervisorSession owner,
        XapiSession xapi,
        VmBackupRequest request,
        IOperationLog log,
        IArtifactLedger ledger,
        CancellationToken cancellationToken)
    {
        var vmRef = await xapi.TryGetByUuidAsync("VM", request.VmId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"VM {request.VmId} does not exist (anymore).");
        var vm = await xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        if (vm.Bool("is_a_template") || vm.Bool("is_a_snapshot") || vm.Bool("is_control_domain"))
        {
            throw new InvalidOperationException($"{vm.Str("name_label")} is not a regular VM.");
        }

        // Snapshot with memory: only a running VM has memory to capture.
        var checkpoint = request.WithMemory && vm.Str("power_state") == "Running";
        if (request.WithMemory && !checkpoint)
        {
            log.Info($"{vm.Str("name_label")} is {vm.Str("power_state")}: it gets a snapshot without memory (only a running VM has memory to capture).");
        }

        // Make sure every disk tracks changes; disks where CBT was just enabled need a full read this time. Disks marked
        // [NOBAK] or left out by the job are left out of the snapshot: fewer disks also make the snapshot shorter.
        var cbtJustEnabled = new HashSet<string>(StringComparer.Ordinal);
        var excluded = new List<(string VdiRef, SnapshotDisk Disk)>();
        var storages = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var snapshotStorages = new HashSet<string>(StringComparer.Ordinal);
        var diskCount = 0;
        var attached = await DisksAsync(xapi, vm, storages, cancellationToken).ConfigureAwait(false);
        var bootDisk = BootDiskKey(vm, attached);
        var choice = VmDiskSelection.Choose(request.Disks, [.. attached.Where(a => !Marked(a.Vdi)).Select(a => Candidate(a.Vbd, a.Vdi, bootDisk))], vm.Str("name_label"));
        Report(choice, log);
        if (choice.NothingLeft)
        {
            throw new InvalidOperationException(
                $"The job leaves out every disk of {vm.Str("name_label")} ({string.Join(", ", attached.Select(a => a.Vdi.Str("name_label")))}): back up at least one of them, " +
                "or take the VM out of the job.");
        }

        foreach (var (vbd, vdi, storage) in attached)
        {
            var marked = Marked(vdi);
            if (marked || choice.Excluded.Contains(vbd.Str("userdevice")))
            {
                var key = vbd.Str("userdevice");
                excluded.Add((vbd.Str("VDI"), new SnapshotDisk(
                    key, vdi.Str("uuid"), string.Empty, vdi.Str("name_label"), vdi.Long("virtual_size"), key == bootDisk,
                    storage.Str("uuid"), storage.Str("name_label"), new Dictionary<string, string> { ["srType"] = storage.Str("type"), ["userdevice"] = key })
                {
                    Exclusion = marked ? DiskExclusions.Marker : DiskExclusions.Job,
                }));
                continue;
            }

            snapshotStorages.Add(vdi.Str("SR"));
            diskCount++;
            if (!vdi.Bool("cbt_enabled"))
            {
                try
                {
                    await xapi.CallAsync("VDI.enable_cbt", cancellationToken, vbd.Str("VDI")).ConfigureAwait(false);
                    cbtJustEnabled.Add(vdi.Str("uuid"));
                    log.Info($"Enabled changed block tracking on disk {vdi.Str("name_label")}.");
                }
                catch (XapiException ex)
                {
                    log.Warning($"Changed block tracking cannot be enabled on disk {vdi.Str("name_label")} ({ex.Code}); it will always be backed up in full.");
                }
            }
        }

        // A snapshot with memory writes the RAM to the VM's suspend storage (else the pool's, else its host's): that storage
        // takes part in the gate and needs room for the RAM.
        var memoryBytes = vm.Long("memory_static_max");
        var needs = new Dictionary<string, long>(StringComparer.Ordinal);
        if (checkpoint)
        {
            var suspendSr = await SuspendStorageAsync(xapi, vm, cancellationToken).ConfigureAwait(false);
            if (suspendSr is null)
            {
                throw new InvalidOperationException(
                    $"{vm.Str("name_label")}: no storage for its memory image. Set the VM's suspend storage (xe vm-param-set uuid={request.VmId} suspend-SR-uuid=<sr>) " +
                    "or the pool's (xe pool-param-set uuid=<pool> suspend-image-SR=<sr>), or back it up without memory.");
            }

            if (!storages.ContainsKey(suspendSr))
            {
                storages[suspendSr] = await xapi.GetRecordAsync("SR", suspendSr, cancellationToken).ConfigureAwait(false);
            }

            snapshotStorages.Add(suspendSr);
            needs[suspendSr] = memoryBytes;
            if (!storages[suspendSr].Bool("shared"))
            {
                log.Info($"{vm.Str("name_label")}: its memory image goes to the local storage '{storages[suspendSr].Str("name_label")}' of its host (the host's suspend storage). " +
                         "A local disk is often slow, which lengthens the pause; a fast shared storage as the VM's or the pool's suspend storage shortens it.");
            }
        }

        var storageText = snapshotStorages.Count == 0 ? "no storage"
            : string.Join(", ", snapshotStorages.Select(s => $"'{storages[s].Str("name_label")}'"));
        var options = owner.Provider.Options;
        XenSnapshotGate.Lease? gate = null;
        var gateWait = TimeSpan.Zero;
        if (options.OneSnapshotPerStorage)
        {
            gate = await owner.Provider.SnapshotGate.EnterAsync(snapshotStorages.Select(s => storages[s].Str("uuid")), cancellationToken).ConfigureAwait(false);
            if (gate.Waited is { } waited)
            {
                gateWait = waited;
                log.Info($"Waited {Seconds(waited)} for the snapshot of another VM on {storageText} (one snapshot at a time per storage).");
            }
        }

        string? snapshotRef = null;
        Guid? taskArtifact = null;
        TimeSpan snapshotTime;

        // The snapshot took the disks left out as well (a checkpoint, or XAPI without ignore_vdis).
        var allCaptured = false;
        GuestFreezeResult? freezeResult;
        string free;
        try
        {
            free = await CheckStorageSpaceAsync(xapi, snapshotStorages, options.MinStorageFreePercent, vm.Str("name_label"), needs, cancellationToken).ConfigureAwait(false);

            // Guest processing: freeze the guest as late as possible. Everything slow (CBT, record reads, waiting for
            // other snapshots) is done by now, because VSS holds writes for at most 10 s and only the snapshot itself
            // may run in that window.
            request.Quiescer?.LeaveOutDisks([.. excluded.Select(e => e.Disk.SourceDiskId)]);
            (var freeze, freezeResult) = await GuestFreezeOrchestration.FreezeAsync(request.Quiescer, log, cancellationToken).ConfigureAwait(false);

            // Snapshot. The task is recorded before waiting so a crash never leaks the snapshot.
            log.Info(checkpoint
                ? $"Creating snapshot with memory (checkpoint) of {vm.Str("name_label")}: the VM pauses while {XenFormat.Bytes(memoryBytes)} RAM are written and {diskCount + excluded.Count} disk(s) are captured, on {free}."
                : $"Creating snapshot of {vm.Str("name_label")}: {diskCount} disk(s) on {free}.", "snapshot");
            var snapshotWatch = Stopwatch.StartNew();
            try
            {
                try
                {
                    snapshotRef = checkpoint
                        ? await CheckpointAsync().ConfigureAwait(false)
                        : await SnapshotAsync(excluded.Count == 0 ? null : new JsonArray([.. excluded.Select(e => (JsonNode?)e.VdiRef)])).ConfigureAwait(false);
                }
                catch (XapiException ex) when (checkpoint && ex.Code == "VM_BAD_POWER_STATE")
                {
                    // The VM stopped (or was suspended) since it was read.
                    log.Warning($"{vm.Str("name_label")} is no longer running ({ex.Code}): it gets a snapshot without memory.");
                    checkpoint = false;
                    snapshotRef = await SnapshotAsync(excluded.Count == 0 ? null : new JsonArray([.. excluded.Select(e => (JsonNode?)e.VdiRef)])).ConfigureAwait(false);
                }
                catch (XapiException ex) when (ex.Code == "MESSAGE_PARAMETER_COUNT_MISMATCH" && excluded.Count > 0)
                {
                    // XAPI before XCP-ng 8.3 has no list of disks to leave out (ignore_vdis): the snapshot takes them, and
                    // their snapshots are discarded unread, as after a checkpoint.
                    log.Info($"XAPI on this pool cannot leave disks out of a snapshot ({ex.Code}): the snapshot takes {string.Join(", ", excluded.Select(e => e.Disk.Name))} " +
                             "as well; they are not read, and their snapshots go with the VM's snapshot.");
                    allCaptured = true;
                    snapshotRef = await SnapshotAsync(null).ConfigureAwait(false);
                }
            }
            finally
            {
                // Thaw right away, also when the snapshot failed.
                snapshotTime = snapshotWatch.Elapsed;
                freezeResult = await GuestFreezeOrchestration.ThawAsync(freeze, freezeResult, snapshotTaken: snapshotRef is not null).ConfigureAwait(false);
            }
        }
        finally
        {
            gate?.Dispose();
        }

        // A checkpoint cannot leave disks out: [NOBAK] disks are captured too and their snapshots discarded below.
        Task<string> CheckpointAsync() => xapi.RunTaskAsync(
            "VM.checkpoint",
            async taskRef => taskArtifact = await ledger.RecordAsync(XenArtifactKinds.XapiTask, string.Empty, taskRef, null, cancellationToken).ConfigureAwait(false),
            options.TaskTimeout,
            TimeSpan.FromMilliseconds(250),
            cancellationToken,
            vmRef,
            request.SnapshotName);

        // Polled every 250 ms: with a frozen guest, every second after the snapshot completes counts against the 10 s.
        Task<string> SnapshotAsync(JsonArray? ignoredDisks)
        {
            JsonNode?[] args = ignoredDisks is null ? [vmRef, request.SnapshotName] : [vmRef, request.SnapshotName, ignoredDisks];
            return xapi.RunTaskAsync(
                "VM.snapshot",
                async taskRef => taskArtifact = await ledger.RecordAsync(XenArtifactKinds.XapiTask, string.Empty, taskRef, null, cancellationToken).ConfigureAwait(false),
                options.TaskTimeout,
                TimeSpan.FromMilliseconds(250),
                cancellationToken,
                args);
        }

        if (freezeResult is not null)
        {
            GuestFreezeOrchestration.Report(log, freezeResult, snapshotTime);
        }

        var snapshot = await xapi.GetRecordAsync("VM", snapshotRef, cancellationToken).ConfigureAwait(false);
        var snapshotUuid = snapshot.Str("uuid");
        var snapshotArtifact = await ledger.RecordAsync(XenArtifactKinds.VmSnapshot, snapshotUuid, snapshotRef, null, cancellationToken).ConfigureAwait(false);
        if (taskArtifact is { } t)
        {
            await ledger.UpdateAsync(t, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);
        }

        // Same log key as "Creating snapshot", which this line replaces: it repeats the storages with their free space.
        log.Info(checkpoint
            ? $"Snapshot with memory {request.SnapshotName} created; the VM was paused for {Seconds(snapshotTime)}: {diskCount + excluded.Count} disk(s) on {free}."
            : $"Snapshot {request.SnapshotName} created in {Seconds(snapshotTime)}: {diskCount} disk(s) on {free}.", "snapshot");

        var disks = new Dictionary<string, DiskState>(StringComparer.Ordinal);
        var captured = new List<(string Disk, DateTimeOffset Time)>();
        XenBackupSession? session = null;
        try
        {
            await xapi.CallAsync("VM.add_to_other_config", cancellationToken, snapshotRef, XenTags.Session, request.SessionId.ToString()).ConfigureAwait(false);
            await xapi.CallAsync("VM.add_to_other_config", cancellationToken, snapshotRef, XenTags.RestorePoint, request.RestorePointId.ToString()).ConfigureAwait(false);

            foreach (var vbdRef in snapshot.Set("VBDs"))
            {
                var vbd = await xapi.GetRecordAsync("VBD", vbdRef, cancellationToken).ConfigureAwait(false);
                if (vbd.Str("type") != "Disk" || XapiRecord.IsNullRef(vbd.Str("VDI")))
                {
                    continue;
                }

                var snapVdiRef = vbd.Str("VDI");
                var snapVdi = await xapi.GetRecordAsync("VDI", snapVdiRef, cancellationToken).ConfigureAwait(false);
                if ((checkpoint || allCaptured) && excluded.FindIndex(e => e.VdiRef == snapVdi.Str("snapshot_of")) is var nobak and >= 0)
                {
                    // A checkpoint (or XAPI without ignore_vdis) captured a disk left out: its snapshot is not backed up and goes at commit.
                    var discardArtifact = await ledger.RecordAsync(XenArtifactKinds.DiscardedVdi, snapVdi.Str("uuid"), snapVdiRef, null, cancellationToken).ConfigureAwait(false);
                    await TagAsync(snapVdiRef).ConfigureAwait(false);
                    var discardKey = $"discard-{vbd.Str("userdevice")}";
                    disks[discardKey] = new DiskState(excluded[nobak].Disk with { Key = discardKey, SnapshotDiskId = snapVdi.Str("uuid") }, snapVdiRef, XapiRecord.NullRef, discardArtifact, false)
                    {
                        CbtUsable = false,
                        Discard = true,
                    };
                    continue;
                }

                if (excluded.FindIndex(e => e.VdiRef == snapVdi.Str("snapshot_of")) is var index and >= 0)
                {
                    // XAPI snapshotted the disk after all: back it up rather than leave its snapshot behind.
                    log.Warning($"XAPI included the disk {excluded[index].Disk.Name} in the snapshot although it was left out; it is backed up.");
                    excluded.RemoveAt(index);
                }

                var artifact = await ledger.RecordAsync(XenArtifactKinds.SnapshotVdi, snapVdi.Str("uuid"), snapVdiRef, null, cancellationToken).ConfigureAwait(false);
                await TagAsync(snapVdiRef).ConfigureAwait(false);

                var sourceRef = snapVdi.Str("snapshot_of");
                var source = XapiRecord.IsNullRef(sourceRef) ? snapVdi : await xapi.GetRecordAsync("VDI", sourceRef, cancellationToken).ConfigureAwait(false);
                if (snapVdi.Time("snapshot_time") is { } capturedAt)
                {
                    captured.Add((source.Str("name_label"), capturedAt));
                }

                var sr = await xapi.GetRecordAsync("SR", snapVdi.Str("SR"), cancellationToken).ConfigureAwait(false);
                var key = vbd.Str("userdevice");
                var disk = new SnapshotDisk(
                    key,
                    source.Str("uuid"),
                    snapVdi.Str("uuid"),
                    source.Str("name_label"),
                    snapVdi.Long("virtual_size"),
                    key == bootDisk,
                    sr.Str("uuid"),
                    sr.Str("name_label"),
                    new Dictionary<string, string> { ["srType"] = sr.Str("type"), ["userdevice"] = key });
                disks[key] = new DiskState(disk, snapVdiRef, sourceRef, artifact, cbtJustEnabled.Contains(source.Str("uuid")))
                {
                    CbtUsable = source.Bool("cbt_enabled"),
                };
            }

            foreach (var (_, disk) in excluded)
            {
                log.Info($"Disk {disk.Name} ({XenFormat.Bytes(disk.CapacityBytes)}) is not backed up: " +
                         (disk.Exclusion == DiskExclusions.Job ? "the job leaves it out" : $"its name contains {XenTags.ExcludeDiskMarker}") +
                         ". A restore of the VM creates it as an empty disk.");
            }

            SnapshotDisk? memory = null;
            VmMetadataBlob? memoryMetadata = null;
            if (checkpoint)
            {
                (memory, memoryMetadata) = await TakeMemoryAsync().ConfigureAwait(false);
            }

            var diskStates = disks.Values.Count(d => !d.Discard);
            var skew = checkpoint ? null : DiskSkew(captured, vm.Str("name_label"), storageText, log);
            var storageNames = snapshotStorages.Select(s => storages[s].Str("name_label")).Order(StringComparer.Ordinal).ToList();
            var metadata = await ExportMetadataAsync(xapi, request.VmId, cancellationToken).ConfigureAwait(false);
            var descriptor = await XenInventory.DescribeVmAsync(xapi, vm, cancellationToken).ConfigureAwait(false);
            session = new XenBackupSession(owner, xapi, log, ledger, descriptor, snapshotRef, snapshotUuid, snapshotArtifact, disks, metadata, request.Telemetry)
            {
                GuestFreeze = freezeResult,
                ExcludedDisks = [.. excluded.Select(e => e.Disk).OrderBy(d => d.Key, StringComparer.Ordinal)],
                Snapshot = new SnapshotFacts(snapshotTime, gateWait, diskStates, storageNames, skew)
                {
                    Method = checkpoint ? SnapshotMethods.Checkpoint : SnapshotMethods.Snapshot,
                },
                Memory = memory,
                MemoryMetadata = memoryMetadata,

                // The checkpoint's metadata names its own disk snapshots, also those of [NOBAK] disks.
                MemoryDiskIds = memory is null ? new Dictionary<string, string>() : disks.Values
                    .Where(d => d.Disk.Locator.ContainsKey("userdevice"))
                    .ToDictionary(d => d.Disk.Locator["userdevice"], d => d.Disk.SnapshotDiskId, StringComparer.Ordinal),
            };
            return session;
        }
        finally
        {
            if (session is null)
            {
                await RollbackAsync(xapi, log, ledger, snapshotUuid, snapshotArtifact, disks.Values).ConfigureAwait(false);
            }
        }

        async Task TagAsync(string vdiRef)
        {
            await xapi.CallAsync("VDI.add_to_other_config", cancellationToken, vdiRef, XenTags.Session, request.SessionId.ToString()).ConfigureAwait(false);
            await xapi.CallAsync("VDI.add_to_other_config", cancellationToken, vdiRef, XenTags.RestorePoint, request.RestorePointId.ToString()).ConfigureAwait(false);
        }

        // The RAM image (the checkpoint's suspend VDI): read like a disk, destroyed at commit; and the checkpoint's own
        // metadata, from which a restore resumes the VM.
        async Task<(SnapshotDisk? Memory, VmMetadataBlob? Metadata)> TakeMemoryAsync()
        {
            var suspendRef = snapshot.Str("suspend_VDI");
            log.Info($"Snapshot with memory: power state {snapshot.Str("power_state")}, template {snapshot.Bool("is_a_template")}, " +
                     $"memory image {(XapiRecord.IsNullRef(suspendRef) ? "none" : suspendRef)}.");
            if (XapiRecord.IsNullRef(suspendRef))
            {
                log.Warning($"The snapshot with memory of {vm.Str("name_label")} has no memory image (suspend VDI); only its disks are backed up.");
                return (null, null);
            }

            var suspend = await xapi.GetRecordAsync("VDI", suspendRef, cancellationToken).ConfigureAwait(false);
            var artifact = await ledger.RecordAsync(XenArtifactKinds.DiscardedVdi, suspend.Str("uuid"), suspendRef, null, cancellationToken).ConfigureAwait(false);
            await TagAsync(suspendRef).ConfigureAwait(false);
            var sr = await xapi.GetRecordAsync("SR", suspend.Str("SR"), cancellationToken).ConfigureAwait(false);
            var image = new SnapshotDisk(
                SnapshotDisk.MemoryKey,
                suspend.Str("uuid"),
                suspend.Str("uuid"),
                "Memory (RAM image)",
                suspend.Long("virtual_size"),
                false,
                sr.Str("uuid"),
                sr.Str("name_label"),
                new Dictionary<string, string> { ["srType"] = sr.Str("type"), ["role"] = "memory", ["vdiType"] = suspend.Str("type") });
            disks[SnapshotDisk.MemoryKey] = new DiskState(image, suspendRef, XapiRecord.NullRef, artifact, false) { CbtUsable = false, Discard = true };
            log.Info($"Memory image {suspend.Str("uuid")} ({XenFormat.Bytes(image.CapacityBytes)}, type {suspend.Str("type")}) on '{sr.Str("name_label")}' is backed up with the disks.");
            return (image, await ExportMetadataAsync(xapi, snapshotUuid, cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// The storage a checkpoint writes the RAM to, in XAPI's order: the VM's suspend SR, else the pool's suspend image SR,
    /// else the suspend image SR of the host the VM runs on (often its local storage: slow, and the pause gets long).
    /// </summary>
    /// <summary>The VM's disks (VBDs of type Disk with a VDI), by device number, with their VDI and SR records.</summary>
    /// <param name="storages">SR records read so far, by reference; filled as SRs are read.</param>
    internal static async Task<List<(JsonObject Vbd, JsonObject Vdi, JsonObject Storage)>> DisksAsync(
        XapiSession xapi, JsonObject vm, Dictionary<string, JsonObject> storages, CancellationToken cancellationToken)
    {
        var disks = new List<(JsonObject Vbd, JsonObject Vdi, JsonObject Storage)>();
        foreach (var vbdRef in vm.Set("VBDs"))
        {
            var vbd = await xapi.GetRecordAsync("VBD", vbdRef, cancellationToken).ConfigureAwait(false);
            if (vbd.Str("type") != "Disk" || XapiRecord.IsNullRef(vbd.Str("VDI")))
            {
                continue;
            }

            var vdi = await xapi.GetRecordAsync("VDI", vbd.Str("VDI"), cancellationToken).ConfigureAwait(false);
            if (!storages.TryGetValue(vdi.Str("SR"), out var storage))
            {
                storages[vdi.Str("SR")] = storage = await xapi.GetRecordAsync("SR", vdi.Str("SR"), cancellationToken).ConfigureAwait(false);
            }

            disks.Add((vbd, vdi, storage));
        }

        return [.. disks.OrderBy(d => int.TryParse(d.Vbd.Str("userdevice"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue)
            .ThenBy(d => d.Vbd.Str("userdevice"), StringComparer.Ordinal)];
    }

    /// <summary>Whether the disk's name carries the marker [NOBAK]: no backup reads it.</summary>
    internal static bool Marked(JsonObject vdi) => vdi.Str("name_label").Contains(XenTags.ExcludeDiskMarker, StringComparison.Ordinal);

    internal static VmDiskCandidate Candidate(JsonObject vbd, JsonObject vdi, string? bootDisk) =>
        new(vbd.Str("userdevice"), vdi.Str("uuid"), vdi.Str("name_label"), vdi.Long("virtual_size"), vbd.Str("userdevice") == bootDisk);

    /// <summary>
    /// The device number of the disk the VM boots from, among its disks by device number. An HVM guest (HVM_boot_policy set:
    /// Windows and most Linux VMs) boots from its first disk: XAPI reads the VBDs' bootable flag for PV guests only, and
    /// tools set it on other disks too (Xen Orchestra on a data disk added when it creates the VM). A PV guest boots from the
    /// disk marked bootable, else the first. Null: the VM has no disk.
    /// </summary>
    internal static string? BootDiskKey(JsonObject vm, IReadOnlyList<(JsonObject Vbd, JsonObject Vdi, JsonObject Storage)> disks)
    {
        if (disks.Count == 0)
        {
            return null;
        }

        var marked = vm.Str("HVM_boot_policy").Length == 0 ? disks.Where(d => d.Vbd.Bool("bootable")).Select(d => d.Vbd).FirstOrDefault() : null;
        return (marked ?? disks[0].Vbd).Str("userdevice");
    }

    /// <summary>Writes what the job's choice of disks says into the session log.</summary>
    private static void Report(VmDiskChoice choice, IOperationLog log)
    {
        foreach (var note in choice.Notes)
        {
            log.Info(note);
        }

        foreach (var warning in choice.Warnings)
        {
            log.Warning(warning);
        }
    }

    private static async Task<string?> SuspendStorageAsync(XapiSession xapi, JsonObject vm, CancellationToken cancellationToken)
    {
        if (!XapiRecord.IsNullRef(vm.Str("suspend_SR")))
        {
            return vm.Str("suspend_SR");
        }

        var pool = (await xapi.GetAllRecordsAsync("pool", cancellationToken).ConfigureAwait(false)).Values.FirstOrDefault();
        if (pool is not null && !XapiRecord.IsNullRef(pool.Str("suspend_image_SR")))
        {
            return pool.Str("suspend_image_SR");
        }

        if (!XapiRecord.IsNullRef(vm.Str("resident_on")))
        {
            var host = await xapi.GetRecordAsync("host", vm.Str("resident_on"), cancellationToken).ConfigureAwait(false);
            if (!XapiRecord.IsNullRef(host.Str("suspend_image_sr")))
            {
                return host.Str("suspend_image_sr");
            }
        }

        return null;
    }

    public GuestFreezeResult? GuestFreeze { get; private init; }

    public SnapshotDisk? Memory { get; private init; }

    public VmMetadataBlob? MemoryMetadata { get; private init; }

    public SnapshotFacts? Snapshot { get; private init; }

    public TimeSpan? ReleaseDuration { get; private set; }

    /// <summary>
    /// XAPI snapshots the disks of a VM one after another (each disk paused on its own), so they are captured at
    /// different moments. The gap between the first and the last <c>snapshot_time</c> (whole seconds) goes to the log and
    /// the metrics; null with fewer than two disks.
    /// </summary>
    private static TimeSpan? DiskSkew(List<(string Disk, DateTimeOffset Time)> captured, string vmName, string storageText, IOperationLog log)
    {
        if (captured.Count < 2)
        {
            return null;
        }

        var first = captured.MinBy(c => c.Time);
        var last = captured.MaxBy(c => c.Time);
        var skew = last.Time - first.Time;
        log.Info(
            $"Disks of {vmName} captured over {skew.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s on {storageText}: XAPI snapshots them one after another " +
            $"(first {first.Disk} at {first.Time:HH:mm:ss}, last {last.Disk} at {last.Time:HH:mm:ss} UTC).");
        return skew;
    }

    public IReadOnlyList<SnapshotDisk> ExcludedDisks { get; private init; } = [];

    /// <summary>
    /// Refuses the snapshot when a storage of the VM has less than <paramref name="minPercent"/> free. Returns the
    /// storages with their free space for the log ("'Alletra' (12.3 % free)").
    /// </summary>
    private static async Task<string> CheckStorageSpaceAsync(
        XapiSession xapi, IEnumerable<string> storageRefs, double minPercent, string vmName, IReadOnlyDictionary<string, long> needs, CancellationToken cancellationToken)
    {
        var parts = new List<string>();
        foreach (var storageRef in storageRefs)
        {
            // Read now, after waiting for other snapshots: they took space meanwhile.
            var storage = await xapi.GetRecordAsync("SR", storageRef, cancellationToken).ConfigureAwait(false);
            var size = storage.Long("physical_size");
            if (size <= 0)
            {
                parts.Add($"'{storage.Str("name_label")}'");
                continue;
            }

            var free = Math.Max(0, size - storage.Long("physical_utilisation"));
            var percent = free * 100.0 / size;
            if (minPercent > 0 && percent < minPercent)
            {
                throw new XenStorageSpaceException(
                    $"Storage '{storage.Str("name_label")}' ({storage.Str("uuid")}) has only {percent.ToString("0.0", CultureInfo.InvariantCulture)} % free " +
                    $"({XenFormat.Bytes(free)} of {XenFormat.Bytes(size)}); a snapshot needs at least {minPercent.ToString("0.#", CultureInfo.InvariantCulture)} % free there. " +
                    $"{vmName} was not snapshotted, so the running VMs keep that space. Free up space on the storage, or change Xen:MinStorageFreePercent.");
            }

            // A snapshot with memory writes the RAM there: it must fit and leave the minimum free.
            if (needs.TryGetValue(storageRef, out var need) && need > 0 && (free - need) * 100.0 / size < Math.Max(0, minPercent))
            {
                throw new XenStorageSpaceException(
                    $"Storage '{storage.Str("name_label")}' ({storage.Str("uuid")}) has {XenFormat.Bytes(free)} free; the snapshot with memory of {vmName} writes " +
                    $"{XenFormat.Bytes(need)} RAM there and must leave {minPercent.ToString("0.#", CultureInfo.InvariantCulture)} % free. Free up space, give the VM another suspend storage, or back it up without memory.");
            }

            parts.Add($"'{storage.Str("name_label")}' ({percent.ToString("0.0", CultureInfo.InvariantCulture)} % free)");
        }

        return parts.Count == 0 ? "no storage" : string.Join(", ", parts);
    }

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.0 s", CultureInfo.InvariantCulture);

    public async Task<ChangedExtents> GetChangedExtentsAsync(SnapshotDisk disk, ChangeToken? since, IOperationLog log, CancellationToken cancellationToken)
    {
        var state = _disks[disk.Key];
        if (disk.Key == SnapshotDisk.MemoryKey)
        {
            return ChangedExtents.Full("the memory image is read in full at every backup", FullReadReasons.MemoryImage);
        }

        if (since is null)
        {
            return ChangedExtents.Full("no previous restore point", FullReadReasons.FirstBackup);
        }

        if (since.Kind != XenTags.ChangeTokenKind)
        {
            return ChangedExtents.Full("previous restore point has no Xen change tracking data", FullReadReasons.NoChangeData);
        }

        if (state.CbtJustEnabled)
        {
            await LogCbtBreakCauseAsync(since.Value, log, cancellationToken).ConfigureAwait(false);
            return ChangedExtents.Full("changed block tracking was (re-)enabled on this disk, e.g. after it was reset by a migration, a storage move or a host or storage crash", FullReadReasons.CbtReenabled);
        }

        if (!XapiRecord.IsNullRef(state.SourceVdiRef))
        {
            var source = await _xapi.GetRecordAsync("VDI", state.SourceVdiRef, cancellationToken).ConfigureAwait(false);
            if (!source.Bool("cbt_enabled"))
            {
                await LogCbtBreakCauseAsync(since.Value, log, cancellationToken).ConfigureAwait(false);
                return ChangedExtents.Full("changed block tracking was disabled on the disk (e.g. after a migration or a host or storage crash)", FullReadReasons.CbtDisabled);
            }
        }

        var baseRef = await _xapi.TryGetByUuidAsync("VDI", since.Value, cancellationToken).ConfigureAwait(false);
        if (baseRef is null)
        {
            return ChangedExtents.Full("the change tracking data of the previous backup no longer exists", FullReadReasons.ChangeDataGone);
        }

        try
        {
            var bitmap = Convert.FromBase64String(await _xapi.CallStringAsync("VDI.list_changed_blocks", cancellationToken, baseRef, state.SnapshotVdiRef).ConfigureAwait(false));
            var extents = _owner.Provider.Options.CbtBitOrder is { } bitOrder
                ? CbtBitmap.Decode(bitmap, disk.CapacityBytes, bitOrder)
                : CbtBitmap.DecodeByteRanges(bitmap, disk.CapacityBytes);
            log.Info($"Disk {disk.Name}: {FormatBytes(CbtBitmap.ChangedBytes(bitmap, disk.CapacityBytes))} changed since the previous backup.");
            return new ChangedExtents(false, null, extents);
        }
        catch (XapiException ex)
        {
            // The storage manager's own words (e.g. "[opterr=Source and target VDI are unrelated]") and the state of the
            // CBT chain: what support needs to tell a broken chain from CBT that is off or a disk format without CBT.
            var detail = Detail(ex);
            log.Warning($"Disk {disk.Name}: XAPI VDI.list_changed_blocks failed: {ex.Code}{(detail.Length > 0 ? ": " + detail : string.Empty)}. " +
                await DescribeCbtAsync(baseRef, state, cancellationToken).ConfigureAwait(false));
            await LogCbtBreakCauseAsync(since.Value, log, cancellationToken).ConfigureAwait(false);
            return ChangedExtents.Full($"changed blocks could not be determined ({ex.Code}{(detail.Length > 0 ? ": " + detail : string.Empty)})", FullReadReasons.CbtError);
        }
        catch (FormatException ex)
        {
            return ChangedExtents.Full($"invalid changed block bitmap ({ex.Message})", FullReadReasons.CbtError);
        }
    }

    public async Task<IDiskSource> OpenReaderAsync(SnapshotDisk disk, DiskReaderOptions options, CancellationToken cancellationToken)
    {
        if (_released)
        {
            throw new InvalidOperationException($"The snapshot of {Vm.Name} was released early; its disks are read from the array snapshot.");
        }

        var state = _disks[disk.Key];
        _log.Info($"Disk {disk.Name}: selecting the transport ({ModeText(options.Transport)}).");
        if (options.Transport == DiskTransportMode.HttpExportOnly)
        {
            return await XenHttpExport.OpenAsync(_owner, _xapi, _log, disk, state.SnapshotVdiRef, cancellationToken).ConfigureAwait(false);
        }

        // The proxy that holds the repository connects to the NBD export itself (spec 2026-11-24-1246, stage 4).
        if (options is { DirectSources: true, DirectProxyId: not null } && await NbdOnProxyAsync(disk, state, options, cancellationToken).ConfigureAwait(false) is { } onProxy)
        {
            return onProxy;
        }

        try
        {
            return await OpenNbdAsync(disk, state, options, cancellationToken).ConfigureAwait(false);
        }
        catch (XenNbdUnavailableException ex) when (options.Transport == DiskTransportMode.Automatic)
        {
            _telemetry?.TransportFallback(disk.StorageName, "nbd", "http-export", ex.Reason);
            _log.Warning(ex.Message);
            _log.Warning(
                $"Disk {disk.Name}: falling back to the HTTP export (export_raw_vdi over HTTPS). It uses one stream per disk and transfers the whole " +
                "allocated disk on every backup, also for incrementals. Set up NBD for faster backups.");
            return await XenHttpExport.OpenAsync(_owner, _xapi, _log, disk, state.SnapshotVdiRef, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ModeText(DiskTransportMode mode) => mode switch
    {
        DiskTransportMode.NbdOnly => "mode NBD only",
        DiskTransportMode.HttpExportOnly => "mode HTTP export only",
        _ => "mode automatic: NBD, otherwise HTTP export",
    };

    /// <summary>
    /// The NBD endpoints the pool offers for the snapshot disk, for the proxy that holds the repository to connect to itself;
    /// null when there is none it may use (then the disk takes the usual way, which says why).
    /// </summary>
    private async Task<IDiskSource?> NbdOnProxyAsync(SnapshotDisk disk, DiskState state, DiskReaderOptions options, CancellationToken cancellationToken)
    {
        var overview = await GetNbdOverviewAsync(cancellationToken).ConfigureAwait(false);
        var infos = await _xapi.CallAsync("VDI.get_nbd_info", cancellationToken, state.SnapshotVdiRef).ConfigureAwait(false) as JsonArray ?? [];
        var candidates = infos.OfType<JsonObject>().ToList();
        var secure = candidates.Where(c => !string.IsNullOrWhiteSpace(c.Str("cert"))).ToList();
        var usable = secure.Count > 0 ? secure : _owner.AllowInsecureNbd ? candidates : [];
        if (usable.Count == 0)
        {
            return null;
        }

        var start = Random.Shared.Next(usable.Count);
        var endpoints = usable.Skip(start).Concat(usable.Take(start)).Select(info =>
        {
            var pem = info.Str("cert");
            var tls = !string.IsNullOrWhiteSpace(pem);
            return new DirectNbdEndpoint(
                info.Str("address"), NbdPort(info), info.Str("exportname"),
                tls ? (string.IsNullOrWhiteSpace(info.Str("subject")) ? info.Str("address") : info.Str("subject")) : null,
                tls ? CertificatePinning.SpkiSha256FromPem(pem) : null,
                DescribeEndpoint(info, overview.InterfaceNames));
        }).ToList();
        _log.Info($"Disk {disk.Name}: XAPI VDI.get_nbd_info (snapshot disk {disk.SnapshotDiskId}) returned {candidates.Count} endpoint(s); " +
                  $"the proxy that holds the repository connects to {(endpoints.Count == 1 ? "it" : "them")} itself: {string.Join(", ", endpoints.Select(e => e.Description))}.");
        return new NbdOnProxy(disk.CapacityBytes, new DirectDiskSource
        {
            Kind = DirectSourceKinds.Nbd,
            Endpoints = endpoints,
            Connections = Math.Clamp(options.Connections, 1, 16),
            MaxInFlightPerConnection = options.MaxInFlightPerConnection,
        });
    }

    /// <summary>A snapshot disk the proxy holding the repository reads over NBD itself; it is not read here.</summary>
    private sealed class NbdOnProxy(long capacity, DirectDiskSource direct) : IProxyDiskSource
    {
        public long Capacity => capacity;

        public string TransportName => "nbd-direct";

        public Core.Proxies.ProxyDiskLocation? Location => null;

        public DirectDiskSource? Direct => direct;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async Task<IDiskSource> OpenNbdAsync(SnapshotDisk disk, DiskState state, DiskReaderOptions options, CancellationToken cancellationToken)
    {
        var overview = await GetNbdOverviewAsync(cancellationToken).ConfigureAwait(false);
        var infos = await _xapi.CallAsync("VDI.get_nbd_info", cancellationToken, state.SnapshotVdiRef).ConfigureAwait(false) as JsonArray ?? [];
        var candidates = infos.OfType<JsonObject>().ToList();
        _log.Info(
            $"Disk {disk.Name}: XAPI VDI.get_nbd_info (snapshot disk {disk.SnapshotDiskId}) returned {candidates.Count} endpoint(s)" +
            (candidates.Count == 0 ? "." : $": {string.Join(", ", candidates.Select(c => DescribeEndpoint(c, overview.InterfaceNames)))}."));
        if (candidates.Count == 0)
        {
            throw new XenNbdUnavailableException(DescribeMissingNbd(disk, overview), "no_endpoint");
        }

        var secure = candidates.Where(c => !string.IsNullOrWhiteSpace(c.Str("cert"))).ToList();
        if (secure.Count == 0 && !_owner.AllowInsecureNbd)
        {
            throw new XenNbdUnavailableException(
                $"Disk {disk.Name}: the pool offers only unencrypted NBD (purpose insecure_nbd): {string.Join(", ", candidates.Select(c => DescribeEndpoint(c, overview.InterfaceNames)))}. " +
                "Allow unencrypted NBD for this pool or set the purpose nbd (TLS) on the network.", "insecure_only");
        }

        // Start at a random endpoint to spread disks across hosts, but try every endpoint before giving up.
        var usable = secure.Count > 0 ? secure : candidates;
        var start = Random.Shared.Next(usable.Count);
        var ordered = usable.Skip(start).Concat(usable.Take(start)).ToList();

        var connections = Math.Clamp(options.Connections, 1, 16);
        var failures = new List<string>();
        foreach (var info in ordered)
        {
            var endpoint = DescribeEndpoint(info, overview.InterfaceNames);
            var connect = CreateConnectOptions(info, options);
            _log.Info($"Disk {disk.Name}: NBD: connecting to {endpoint} …");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            NbdConnectionPool pool;
            try
            {
                pool = await NbdConnectionPool.CreateAsync(ct => NbdClient.ConnectAsync(connect, ct), connections, options.MaxInFlightPerConnection, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or SocketException or AuthenticationException && !cancellationToken.IsCancellationRequested)
            {
                var reason = ConnectFailureReason(ex);
                _telemetry?.NbdConnect(disk.StorageName, connect.Host, watch.Elapsed, ConnectResult(ex));
                failures.Add($"{endpoint}: {reason}");
                _log.Warning($"Disk {disk.Name}: NBD: connection to {endpoint} failed after {watch.ElapsedMilliseconds} ms: {reason}");
                continue;
            }

            if (pool.Size != disk.CapacityBytes)
            {
                await pool.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Disk {disk.Name}: NBD export size {pool.Size} at {endpoint} does not match the disk size {disk.CapacityBytes}.");
            }

            _telemetry?.NbdConnect(disk.StorageName, connect.Host, watch.Elapsed, NbdConnectResults.Ok);
            _log.Info(
                $"Disk {disk.Name}: NBD: connected to {endpoint} in {watch.ElapsedMilliseconds} ms " +
                $"({(pool.UsesTls ? $"TLS {TlsVersion(pool.TlsProtocol)}" : "unencrypted")}, {(pool.NegotiatedWithGo ? "NBD_OPT_GO" : "NBD_OPT_EXPORT_NAME")}, " +
                $"export size {XenFormat.Bytes(pool.Size)}, max request {XenFormat.Bytes(pool.MaxPayload)}, {pool.OpenConnections} of {connections} connection(s) open). Reading via NBD.");
            var host = connect.Host;
            return new NbdDiskReader(pool, connections * options.MaxInFlightPerConnection,
                reconnects => _telemetry?.NbdReconnects(disk.StorageName, host, reconnects), host);
        }

        throw new XenNbdUnavailableException(
            $"Disk {disk.Name}: no NBD endpoint offered by the pool is usable from this backup server ({Environment.MachineName}). Tried: {string.Join("; ", failures)}. " +
            "Check that the backup server reaches these addresses on the listed TCP ports, that the service xapi-nbd runs on the hosts (systemctl status xapi-nbd) " +
            "and that no firewall between them blocks the port.", "unreachable");
    }

    private static string TlsVersion(SslProtocols protocol) => protocol switch
    {
        SslProtocols.Tls13 => "1.3",
        SslProtocols.Tls12 => "1.2",
        _ => protocol.ToString(),
    };

    private static NbdConnectOptions CreateConnectOptions(JsonObject info, DiskReaderOptions options)
    {
        var pem = info.Str("cert");
        return new NbdConnectOptions
        {
            Host = info.Str("address"),
            Port = NbdPort(info),
            ExportName = info.Str("exportname"),
            TlsMode = string.IsNullOrWhiteSpace(pem) ? NbdTlsMode.Disabled : NbdTlsMode.Required,
            TlsTargetHost = string.IsNullOrWhiteSpace(info.Str("subject")) ? info.Str("address") : info.Str("subject"),
            ServerCertificateValidation = string.IsNullOrWhiteSpace(pem)
                ? null
                : CertificatePinning.CreateValidator(TlsTrustMode.Pinned, [CertificatePinning.SpkiSha256FromPem(pem)]),
            MaxInFlight = options.MaxInFlightPerConnection,
        };
    }

    private static int NbdPort(JsonObject info) => info.Long("port") is > 0 and var port ? (int)port : NbdProtocol.DefaultPort;

    /// <summary>"10.0.0.5:10809 (host xcp-ng1, network Storage101, TLS)".</summary>
    private static string DescribeEndpoint(JsonObject info, IReadOnlyDictionary<string, string> interfaceNames)
    {
        var address = info.Str("address");
        var endpoint = address.Contains(':', StringComparison.Ordinal) ? $"[{address}]:{NbdPort(info)}" : $"{address}:{NbdPort(info)}";
        var tls = string.IsNullOrWhiteSpace(info.Str("cert")) ? "unencrypted" : "TLS";
        return interfaceNames.TryGetValue(address, out var where) ? $"{endpoint} ({where}, {tls})" : $"{endpoint} ({tls})";
    }

    private static string ConnectResult(Exception ex) => ex switch
    {
        TimeoutException => NbdConnectResults.Timeout,
        AuthenticationException => NbdConnectResults.Tls,
        NbdException { InnerException: SocketException { SocketErrorCode: SocketError.TimedOut } } or SocketException { SocketErrorCode: SocketError.TimedOut } => NbdConnectResults.Timeout,
        NbdException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused } } or SocketException { SocketErrorCode: SocketError.ConnectionRefused } => NbdConnectResults.Refused,
        _ => NbdConnectResults.Error,
    };

    private static string ConnectFailureReason(Exception ex) => ex switch
    {
        NbdException { InnerException: SocketException socket } => $"{socket.Message} ({socket.SocketErrorCode})",
        SocketException socket => $"{socket.Message} ({socket.SocketErrorCode})",
        AuthenticationException => $"TLS handshake failed, the server certificate does not match the one reported by XAPI ({ex.Message})",
        _ => ex.Message,
    };

    /// <summary>
    /// Reads networks, host interfaces and hosts once per session and logs which networks carry NBD and which
    /// addresses the hosts have on them. Also maps interface addresses to "host X, network Y" for messages.
    /// </summary>
    private async Task<NbdOverview> GetNbdOverviewAsync(CancellationToken cancellationToken)
    {
        if (_nbdOverview is not null)
        {
            return _nbdOverview;
        }

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var networks = await _xapi.GetAllRecordsAsync("network", cancellationToken).ConfigureAwait(false);
            var pifs = await _xapi.GetAllRecordsAsync("PIF", cancellationToken).ConfigureAwait(false);
            var hosts = await _xapi.GetAllRecordsAsync("host", cancellationToken).ConfigureAwait(false);
            foreach (var pif in pifs.Values)
            {
                var where = $"host {NameOf(hosts, pif.Str("host"))}, network {NameOf(networks, pif.Str("network"))}";
                if (pif.Str("IP") is { Length: > 0 } ip)
                {
                    names.TryAdd(ip, where);
                }

                foreach (var ipv6 in pif.Set("IPv6"))
                {
                    names.TryAdd(ipv6.Split('/')[0], where);
                }
            }

            var nbdNetworks = networks
                .Where(n => n.Value.Set("purpose").Any(p => p is "nbd" or "insecure_nbd"))
                .Select(n =>
                {
                    var interfaces = pifs.Values
                        .Where(p => p.Str("network") == n.Key)
                        .Select(p => $"{NameOf(hosts, p.Str("host"))}: {(p.Str("IP") is { Length: > 0 } ip ? ip : "no IP address")}")
                        .ToList();
                    return $"{n.Value.Str("name_label")} [{string.Join(", ", n.Value.Set("purpose"))}] ({(interfaces.Count == 0 ? "no host interface" : string.Join(", ", interfaces))})";
                })
                .ToList();
            _log.Info(
                $"NBD check: XAPI network/PIF/host.get_all_records returned {networks.Count} network(s), {pifs.Count} host interface(s), {hosts.Count} host(s). " +
                $"Networks with NBD purpose: {(nbdNetworks.Count == 0 ? "none" : string.Join("; ", nbdNetworks))}.");
            return _nbdOverview = new NbdOverview(names, nbdNetworks, true);
        }
        catch (Exception ex) when (ex is XapiException or HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"NBD check: the networks of the pool could not be read ({ex.Message}); endpoints are listed by address only.");
            return _nbdOverview = new NbdOverview(names, [], false);
        }
    }

    private static string DescribeMissingNbd(SnapshotDisk disk, NbdOverview overview)
    {
        const string Command = "xe network-param-add param-name=purpose param-key=nbd uuid=<network-uuid>";
        if (!overview.NetworksKnown)
        {
            return $"Disk {disk.Name}: no NBD-enabled network reaches storage '{disk.StorageName}'. Set the NBD purpose on a network: {Command}";
        }

        if (overview.NbdNetworks.Count == 0)
        {
            return $"Disk {disk.Name}: no network of the pool has the NBD purpose. Set it on a network that the backup server can reach " +
                   $"and on which the hosts have an IP address: {Command}";
        }

        return $"Disk {disk.Name}: the pool offers no NBD endpoint for storage '{disk.StorageName}'. Networks with NBD purpose: {string.Join("; ", overview.NbdNetworks)}. " +
               "XAPI only offers hosts that have an IP address on such a network and can access the storage.";
    }

    private static string NameOf(Dictionary<string, JsonObject> records, string reference) =>
        records.TryGetValue(reference, out var record) && record.Str("name_label") is { Length: > 0 } name ? name : "?";

    private sealed record NbdOverview(IReadOnlyDictionary<string, string> InterfaceNames, IReadOnlyList<string> NbdNetworks, bool NetworksKnown);

    public ChangeToken? GetNewChangeToken(SnapshotDisk disk) =>
        _disks.TryGetValue(disk.Key, out var state) && state.CbtUsable ? new ChangeToken(XenTags.ChangeTokenKind, state.Disk.SnapshotDiskId) : null;

    /// <summary>Every disk keeps CBT metadata (data_destroy) and the snapshot has no memory image.</summary>
    public bool CanReleaseEarly => Memory is null && _disks.Values.All(d => d.CbtUsable && !d.Discard);

    /// <summary>
    /// Removes the snapshot VM and reduces its disks to CBT metadata now (the disks are read from an array snapshot). The
    /// metadata VDIs stay Active in the ledger: removed if the backup fails, kept for the next incremental at commit.
    /// Throws only while the snapshot is still whole; a disk that cannot be reduced yet is reduced again at commit.
    /// </summary>
    public async Task ReleaseSnapshotAsync(IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (!CanReleaseEarly)
        {
            throw new InvalidOperationException($"The snapshot of {Vm.Name} cannot be released before its disks are read.");
        }

        var watch = Stopwatch.StartNew();
        await _xapi.CallAsync("VM.destroy", cancellationToken, _snapshotRef).ConfigureAwait(false);
        await _ledger.UpdateAsync(_snapshotArtifact, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);
        _released = true;
        foreach (var state in _disks.Values)
        {
            try
            {
                await XenHypervisorSession.DataDestroyAsync(_xapi, state.SnapshotVdiRef, log, cancellationToken, _owner.Provider.Options.SnapshotReleaseTimeout).ConfigureAwait(false);
                _metadataOnly.Add(state.Disk.Key);
            }
            catch (Exception ex) when (ex is XenSnapshotInUseException or XapiException or HttpRequestException or IOException)
            {
                log.Warning($"Disk {state.Disk.Name}: its snapshot disk is not reduced to change tracking data yet ({ex.Message}); tried again when the backup is finished.");
            }
        }

        ReleaseDuration = watch.Elapsed;
        log.Info($"Snapshot of {Vm.Name} released before its disks are read (reduced to change tracking data in {watch.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s).");
    }

    /// <summary>
    /// For a backup from an array snapshot: each disk's SR, its layout (LVHD for LVM over iSCSI or FC), and the chain of
    /// the snapshot VDI down through its base copies (sm_config vhd-parent) with their sizes, as XAPI reports them now.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, Backdafuckup.Core.Arrays.ArrayDiskFacts>> GetArrayDisksAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, Backdafuckup.Core.Arrays.ArrayDiskFacts>(StringComparer.Ordinal);
        foreach (var state in _disks.Values.Where(d => !d.Discard))
        {
            var srRef = await _xapi.TryGetByUuidAsync("SR", state.Disk.StorageId, cancellationToken).ConfigureAwait(false);
            if (srRef is null)
            {
                continue;
            }

            var sr = await _xapi.GetRecordAsync("SR", srRef, cancellationToken).ConfigureAwait(false);
            if (sr.Str("type") is not ("lvmoiscsi" or "lvmohba"))
            {
                continue;
            }

            var chain = new List<Backdafuckup.Core.Arrays.ArrayChainMember>();
            var vdi = await _xapi.GetRecordAsync("VDI", state.SnapshotVdiRef, cancellationToken).ConfigureAwait(false);
            while (vdi is not null && chain.Count < 64)
            {
                chain.Add(new Backdafuckup.Core.Arrays.ArrayChainMember(vdi.Str("uuid"), vdi.Long("virtual_size"), vdi.Long("physical_utilisation")));
                var parent = vdi.Map("sm_config").GetValueOrDefault("vhd-parent");
                vdi = parent is { Length: > 0 } && await _xapi.TryGetByUuidAsync("VDI", parent, cancellationToken).ConfigureAwait(false) is { } parentRef
                    ? await _xapi.GetRecordAsync("VDI", parentRef, cancellationToken).ConfigureAwait(false)
                    : null;
            }

            result[state.Disk.Key] = new Backdafuckup.Core.Arrays.ArrayDiskFacts(state.Disk.StorageId, Backdafuckup.Core.Arrays.StorageLayout.Lvhd, chain);
        }

        return result;
    }

    public async Task CommitAsync(IOperationLog log, CancellationToken cancellationToken)
    {
        if (_released)
        {
            // The snapshot VM is gone already; its CBT metadata now belongs to the restore point. A disk not reduced yet is
            // reduced now (or by the background retry, which finds its row CommitPending).
            foreach (var state in _disks.Values.Where(d => !_metadataOnly.Contains(d.Disk.Key)))
            {
                await _ledger.UpdateAsync(state.Artifact, ArtifactState.CommitPending, null, cancellationToken).ConfigureAwait(false);
            }

            foreach (var state in _disks.Values)
            {
                if (!_metadataOnly.Contains(state.Disk.Key))
                {
                    try
                    {
                        await XenHypervisorSession.DataDestroyAsync(_xapi, state.SnapshotVdiRef, log, cancellationToken, _owner.Provider.Options.SnapshotReleaseTimeout).ConfigureAwait(false);
                    }
                    catch (XenSnapshotInUseException ex)
                    {
                        _commitDeferred = true;
                        throw new SnapshotCleanupDeferredException(
                            $"Disk {state.Disk.Name}: {ex.Message}. The restore point is complete. The snapshot disk of '{Vm.Name}' is reduced to change tracking data in the background " +
                            "(retried every 10 minutes and at service start).",
                            ex);
                    }
                }

                await _ledger.UpdateAsync(state.Artifact, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);
            }

            _committed = true;
            return;
        }

        var watch = Stopwatch.StartNew();
        foreach (var state in _disks.Values)
        {
            await _ledger.UpdateAsync(state.Artifact, ArtifactState.CommitPending, null, cancellationToken).ConfigureAwait(false);
        }

        await _ledger.UpdateAsync(_snapshotArtifact, ArtifactState.CommitPending, null, cancellationToken).ConfigureAwait(false);

        // The snapshot VM goes first: VDI.data_destroy refuses a disk that still has a VBD, also the unattached VBD of
        // the snapshot VM (VDI_IN_USE). VM.destroy removes the VM and its VBDs but keeps the disks.
        await _xapi.CallAsync("VM.destroy", cancellationToken, _snapshotRef).ConfigureAwait(false);
        await _ledger.UpdateAsync(_snapshotArtifact, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);

        foreach (var state in _disks.Values)
        {
            try
            {
                if (state.CbtUsable)
                {
                    await XenHypervisorSession.DataDestroyAsync(_xapi, state.SnapshotVdiRef, log, cancellationToken, _owner.Provider.Options.SnapshotReleaseTimeout).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        await _xapi.CallAsync("VDI.destroy", cancellationToken, state.SnapshotVdiRef).ConfigureAwait(false);
                    }
                    catch (XapiException ex) when (ex.Code == "HANDLE_INVALID" && state.Discard)
                    {
                        // VM.destroy of a snapshot with memory may have taken its memory image along.
                    }
                }
            }
            catch (XenSnapshotInUseException ex)
            {
                // Keep the snapshot: the ledger rows stay CommitPending and the background retry finishes the job.
                _commitDeferred = true;
                throw new SnapshotCleanupDeferredException(
                    $"Disk {state.Disk.Name}: {ex.Message}. The restore point is complete. The snapshot disk of '{Vm.Name}' is kept for now and reduced to " +
                    "change tracking data in the background (retried every 10 minutes and at service start).",
                    ex);
            }

            await _ledger.UpdateAsync(state.Artifact, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);
        }

        _committed = true;
        ReleaseDuration = watch.Elapsed;
        log.Info("Snapshot removed; change tracking data kept for the next incremental backup.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_committed && _released)
        {
            // Released early, then the backup failed: its CBT metadata VDIs belong to no restore point.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            foreach (var disk in _disks.Values)
            {
                try
                {
                    await XenHypervisorSession.DestroyVdiByUuidAsync(_xapi, disk.Disk.SnapshotDiskId, _log, timeout.Token).ConfigureAwait(false);
                    await _ledger.UpdateAsync(disk.Artifact, ArtifactState.Done, null, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is XapiException or HttpRequestException or IOException or OperationCanceledException)
                {
                    _log.Warning($"The change tracking data of {disk.Disk.Name} could not be removed ({ex.Message}); it is removed later.");
                    await _ledger.UpdateAsync(disk.Artifact, ArtifactState.CleanupPending, null, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        else if (!_committed && !_commitDeferred)
        {
            await RollbackAsync(_xapi, _log, _ledger, SnapshotId, _snapshotArtifact, _disks.Values).ConfigureAwait(false);
        }

        await _xapi.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task RollbackAsync(XapiSession xapi, IOperationLog log, IArtifactLedger ledger, string snapshotUuid, Guid snapshotArtifact, IEnumerable<DiskState> disks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            await XenHypervisorSession.DestroySnapshotVmAsync(xapi, snapshotUuid, destroyDisks: true, log, timeout.Token).ConfigureAwait(false);
            foreach (var disk in disks)
            {
                await XenHypervisorSession.DestroyVdiByUuidAsync(xapi, disk.Disk.SnapshotDiskId, log, timeout.Token).ConfigureAwait(false);
                await ledger.UpdateAsync(disk.Artifact, ArtifactState.Done, null, timeout.Token).ConfigureAwait(false);
            }

            await ledger.UpdateAsync(snapshotArtifact, ArtifactState.Done, null, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is XapiException or HttpRequestException or IOException or OperationCanceledException)
        {
            log.Warning($"The snapshot could not be removed ({ex.Message}); it will be cleaned up automatically later.");
            await ledger.UpdateAsync(snapshotArtifact, ArtifactState.CleanupPending, null, CancellationToken.None).ConfigureAwait(false);
            foreach (var disk in disks)
            {
                await ledger.UpdateAsync(disk.Artifact, ArtifactState.CleanupPending, null, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task<VmMetadataBlob> ExportMetadataAsync(XapiSession xapi, string vmUuid, CancellationToken cancellationToken)
    {
        var query = $"export_metadata?session_id={Uri.EscapeDataString(xapi.SessionRef)}&uuid={Uri.EscapeDataString(vmUuid)}&export_snapshots=false";
        using var response = await xapi.Transport.SendHandlerAsync(HttpMethod.Get, query, null, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"export_metadata failed: HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }

        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return new VmMetadataBlob(XenTags.MetadataFormat, content);
    }

    /// <summary>The non-empty parameters of an XAPI error (for SR_BACKEND_FAILURE_*: the storage manager's message).</summary>
    private static string Detail(XapiException ex) =>
        string.Join("; ", ex.Parameters.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    /// <summary>
    /// Once per VM, when a disk's change tracking chain broke: the VM's migrations and the host restarts XAPI recorded since
    /// the previous backup's snapshot (<paramref name="baseVdiUuid"/>), the usual reason on XCP-ng. Best effort: a failed
    /// lookup is named in the log and never fails the backup.
    /// </summary>
    private async Task LogCbtBreakCauseAsync(string baseVdiUuid, IOperationLog log, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _cbtBreakLogged, 1) != 0)
        {
            return;
        }

        try
        {
            var baseRef = await _xapi.TryGetByUuidAsync("VDI", baseVdiUuid, cancellationToken).ConfigureAwait(false);
            var since = baseRef is null ? null : (await _xapi.GetRecordAsync("VDI", baseRef, cancellationToken).ConfigureAwait(false)).Time("snapshot_time");
            if (since is null)
            {
                log.Info($"Changed block tracking of {Vm.Name}: the time of the previous backup's snapshot ({baseVdiUuid}) is unknown, so migrations and host restarts since then are not looked up.");
                return;
            }

            log.Warning(await XenCbtBreak.DescribeAsync(_xapi, Vm.VmId, Vm.Name, since.Value, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is XapiException or HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            log.Warning($"Changed block tracking of {Vm.Name}: looking up migrations (XAPI message.get) and host restarts since the previous backup failed: {ex.Message}");
        }
    }

    /// <summary>Type, storage, CBT flag and time of the previous backup's tracking data, the new snapshot and the disk (best effort).</summary>
    private async Task<string> DescribeCbtAsync(string baseRef, DiskState state, CancellationToken cancellationToken)
    {
        var storages = new Dictionary<string, string>(StringComparer.Ordinal);
        async Task<string> Storage(string srRef)
        {
            if (!storages.TryGetValue(srRef, out var name))
            {
                try
                {
                    name = XapiRecord.IsNullRef(srRef) ? "unknown" : (await _xapi.GetRecordAsync("SR", srRef, cancellationToken).ConfigureAwait(false)).Str("name_label");
                }
                catch (XapiException ex)
                {
                    name = ex.Code;
                }

                storages[srRef] = name;
            }

            return name;
        }

        async Task<string> Describe(string label, string reference)
        {
            try
            {
                var vdi = await _xapi.GetRecordAsync("VDI", reference, cancellationToken).ConfigureAwait(false);
                var smConfig = vdi.Map("sm_config");
                var format = smConfig.TryGetValue("vdi_type", out var type) ? type : smConfig.TryGetValue("image-format", out var image) ? image : "unknown";
                var time = vdi.Bool("is_a_snapshot") ? $", taken {vdi.Str("snapshot_time")}" : string.Empty;
                return $"{label} {vdi.Str("uuid")} (type {vdi.Str("type")}, format {format}, storage {await Storage(vdi.Str("SR")).ConfigureAwait(false)}, " +
                    $"CBT {(vdi.Bool("cbt_enabled") ? "on" : "off")}{time})";
            }
            catch (XapiException ex)
            {
                return $"{label}: {ex.Code}";
            }
        }

        var parts = new List<string>
        {
            await Describe("previous backup's tracking data", baseRef).ConfigureAwait(false),
            await Describe("this backup's snapshot", state.SnapshotVdiRef).ConfigureAwait(false),
        };
        if (!XapiRecord.IsNullRef(state.SourceVdiRef))
        {
            parts.Add(await Describe("the disk", state.SourceVdiRef).ConfigureAwait(false));
        }

        return "CBT state: " + string.Join("; ", parts) + ".";
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0 GiB", CultureInfo.InvariantCulture)
        : bytes >= 1L << 20 ? (bytes / (double)(1L << 20)).ToString("0.0 MiB", CultureInfo.InvariantCulture)
        : (bytes / 1024).ToString("0 KiB", CultureInfo.InvariantCulture);

    private sealed record DiskState(SnapshotDisk Disk, string SnapshotVdiRef, string SourceVdiRef, Guid Artifact, bool CbtJustEnabled)
    {
        /// <summary>CBT metadata can be kept for the next incremental only if the source disk tracks changes.</summary>
        public bool CbtUsable { get; init; } = true;

        /// <summary>Not a disk of the restore point (the memory image, a [NOBAK] disk a checkpoint captured): destroyed at commit.</summary>
        public bool Discard { get; init; }
    }
}

/// <summary>Exposes an NBD connection pool as a data-mover disk reader.</summary>
internal sealed class NbdDiskReader(NbdConnectionPool pool, int maxConcurrentRequests, Action<int>? reportReconnects = null, string remoteHost = "")
    : IDiskReader, INetworkDiskSource
{
    public string RemoteHost => remoteHost;

    public long Capacity => pool.Size;

    public string TransportName => "nbd";

    public int MaxRequestBytes => pool.MaxPayload;

    public int MaxConcurrentRequests => Math.Max(1, maxConcurrentRequests);

    public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
        pool.ReadAsync(offset, destination, cancellationToken);

    public ValueTask DisposeAsync()
    {
        if (pool.Reconnects > 0)
        {
            reportReconnects?.Invoke(pool.Reconnects);
        }

        return pool.DisposeAsync();
    }
}
