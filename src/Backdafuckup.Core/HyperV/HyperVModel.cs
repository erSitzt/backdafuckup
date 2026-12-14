using Backdafuckup.Core.Proxies;

namespace Backdafuckup.Core.HyperV;

/// <summary>
/// The operations a host agent with the Hyper-V capability runs for the server (spec 2026-12-13-2014): WMI
/// <c>root\virtualization\v2</c>, <c>root\MSCluster</c> and virtdisk.dll on the host itself.
/// </summary>
public static class HyperVOps
{
    /// <summary>
    /// The host, its cluster and its VMs (<see cref="HyperVResult.Host"/>, <see cref="HyperVResult.Vms"/>); with
    /// <see cref="HyperVCommand.VmId"/> only that VM, if it is registered on this host (in a cluster: its owner).
    /// </summary>
    public const string Inventory = "inventory";

    /// <summary>
    /// The areas of the VHDX chain at <see cref="HyperVCommand.Path"/> that hold data (<see cref="HyperVResult.Changes"/>):
    /// what a full backup reads.
    /// </summary>
    public const string Allocated = "allocated";

    /// <summary>
    /// A recovery checkpoint of <see cref="HyperVCommand.VmId"/> with <see cref="HyperVCommand.Consistency"/>; Hyper-V
    /// refusing the application-consistent one gives a crash-consistent one with <see cref="HyperVCheckpoint.Warning"/>.
    /// </summary>
    public const string Checkpoint = "checkpoint";

    /// <summary>
    /// The ranges of <see cref="HyperVCommand.Path"/> (a frozen file of a checkpoint) changed since
    /// <see cref="HyperVCommand.RctId"/> (<c>QueryChangesVirtualDisk</c>).
    /// </summary>
    public const string QueryChanges = "query-changes";

    /// <summary>Turns the checkpoint <see cref="HyperVCommand.SnapshotId"/> into a reference point (<c>ConvertToReferencePoint</c>).</summary>
    public const string ConvertToReferencePoint = "convert";

    /// <summary>Removes the checkpoint <see cref="HyperVCommand.SnapshotId"/> (a backup that did not complete).</summary>
    public const string DestroySnapshot = "destroy-snapshot";

    /// <summary>Removes the reference point <see cref="HyperVCommand.ReferencePointId"/> (superseded by a newer restore point).</summary>
    public const string DestroyReferencePoint = "destroy-reference-point";

    /// <summary>Our recovery checkpoints and reference points on the host (<see cref="HyperVResult.Artifacts"/>).</summary>
    public const string Artifacts = "artifacts";

    /// <summary>Creates a VM from <see cref="HyperVCommand.Define"/> (<c>DefineSystem</c>, <c>AddResourceSettings</c>).</summary>
    public const string DefineVm = "define-vm";

    /// <summary>Starts, shuts down (guest), turns off or removes <see cref="HyperVCommand.VmId"/> (<see cref="HyperVCommand.State"/>).</summary>
    public const string SetState = "set-state";

    /// <summary>Renames <see cref="HyperVCommand.VmId"/> to <see cref="HyperVCommand.Name"/>.</summary>
    public const string Rename = "rename";

    /// <summary>
    /// Creates the folder <see cref="HyperVCommand.Name"/> in <see cref="HyperVCommand.Path"/>, or Name_1, Name_2, … when it
    /// exists already, and answers its path (<see cref="HyperVResult.Path"/>): the folder of a restored VM.
    /// </summary>
    public const string MakeFolder = "make-folder";

    /// <summary>
    /// Deletes the VHDX file at <see cref="HyperVCommand.Path"/> that a restore created (gone already is fine; a file a VM
    /// uses is refused by the host).
    /// </summary>
    public const string DeleteFile = "delete-file";

    /// <summary>
    /// A standard checkpoint of <see cref="HyperVCommand.VmId"/>, which must be off, named <see cref="HyperVCommand.Name"/>
    /// (<see cref="HyperVResult.Checkpoint"/>, with <see cref="HyperVFrozenDisk.Current"/>): the safety checkpoint of a quick
    /// rollback, which writes into the files the VM uses after it.
    /// </summary>
    public const string SafetyCheckpoint = "safety-checkpoint";

    /// <summary>
    /// Applies the checkpoint <see cref="HyperVCommand.SnapshotId"/> of <see cref="HyperVCommand.VmId"/> and removes it: the
    /// VM is as it was when it was taken (a quick rollback that failed).
    /// </summary>
    public const string ApplyCheckpoint = "apply-checkpoint";

    /// <summary>
    /// Removes the checkpoint <see cref="HyperVCommand.SnapshotId"/> of <see cref="HyperVCommand.VmId"/>, merging the files
    /// written after it into its own (a quick rollback that finished); <see cref="HyperVResult.Pending"/> when the merge
    /// still runs after an hour.
    /// </summary>
    public const string RemoveCheckpoint = "remove-checkpoint";

    /// <summary>
    /// Turns resilient change tracking of <see cref="HyperVCommand.Path"/>, a disk file of <see cref="HyperVCommand.VmId"/>
    /// (which must be off), off and on again: what was written into it without Hyper-V is then not missed by an incremental,
    /// because the next backup finds new tracking and reads the disk in full.
    /// </summary>
    public const string ResetTracking = "reset-tracking";

    /// <summary>
    /// Presents the disks of the instant recovery <see cref="HyperVCommand.Instant"/> on this host: overlays in its folder,
    /// each disk read from the restore point the server serves on a tunnel (stream and token per disk), through the agent's
    /// loopback iSCSI target; the disks arrive offline, ready to be pass-through disks of a VM. Presenting it again (after a
    /// restart of the server) only connects the disks to their new sources. <see cref="HyperVResult.Instant"/> has the disk
    /// numbers.
    /// </summary>
    public const string InstantPresent = "instant-present";

    /// <summary>The state of the instant recovery <see cref="HyperVCommand.Instant"/> (<see cref="HyperVResult.Instant"/>): its disks' sources, overlays and move.</summary>
    public const string InstantStatus = "instant-status";

    /// <summary>
    /// Starts copying the disks of the instant recovery into dynamic VHDX files in the folder <see cref="HyperVCommand.Path"/>
    /// while the VM runs; <see cref="InstantStatus"/> follows it.
    /// </summary>
    public const string InstantMove = "instant-move";

    /// <summary>
    /// After the copy: shuts the VM <see cref="HyperVCommand.VmId"/> down cleanly, copies what it wrote since, puts the VHDX
    /// files in place of its pass-through disks, starts it if it ran, and ends the presentation.
    /// </summary>
    public const string InstantSwitch = "instant-switch";

    /// <summary>Ends the presentation of the instant recovery: logs out, stops its target, deletes its overlays (the VM is removed before).</summary>
    public const string InstantRemove = "instant-remove";

    /// <summary>
    /// The files of the recovery checkpoint <see cref="HyperVCommand.SnapshotId"/> that hold the VM's guest state, with
    /// their sizes and SHA-256 (<see cref="HyperVResult.GuestState"/>): its configuration (<c>.vmcx</c>), guest state
    /// (<c>.vmgs</c>: UEFI variables and vTPM) and runtime state (<c>.vmrs</c>). Spec 2026-12-14-1553, D (spike H6).
    /// </summary>
    public const string GuestState = "guest-state";

    /// <summary>
    /// Up to <see cref="HyperVGuestStateFiles.PieceBytes"/> bytes at <see cref="HyperVCommand.Offset"/> of the file
    /// <see cref="HyperVCommand.Path"/> (<see cref="HyperVResult.Data"/>): only a <c>.vmcx</c>, <c>.vmgs</c> or <c>.vmrs</c>
    /// file, opened read-only while Hyper-V may still use it. A file travels in pieces: an agent message is at most 1 MiB.
    /// </summary>
    public const string ReadFile = "read-file";

    /// <summary>
    /// Writes <see cref="HyperVCommand.Data"/> at <see cref="HyperVCommand.Offset"/> of a staged guest state file
    /// (<see cref="HyperVGuestStateFiles.IsStaged"/>): offset 0 creates it (never an existing file), any other offset
    /// appends at its end.
    /// </summary>
    public const string WriteFile = "write-file";

    /// <summary>
    /// The staged <c>.vmgs</c> at <see cref="HyperVCommand.Path"/> replaces the guest state file of
    /// <see cref="HyperVCommand.VmId"/>, a new VM that is off and has no checkpoints, before its first start; with
    /// <see cref="HyperVCommand.NewKeyProtector"/> the VM first gets a new local key protector and then its vTPM. The
    /// staging folder is deleted afterwards.
    /// </summary>
    public const string RestoreGuestState = "restore-guest-state";

    /// <summary>
    /// A VM from the staged recovery checkpoint files at <see cref="HyperVCommand.Path"/> (its <c>.vmcx</c>), with a new id
    /// and without the backed-up disks, then set up as <see cref="HyperVCommand.Define"/> says (its configuration goes into
    /// <see cref="HyperVVmDefinition.Path"/> itself): <see cref="HyperVResult.VmId"/>. Its vTPM keeps its contents, which
    /// only a host holding the original's key protector guardian can unwrap: a test start of a copy without disks decides,
    /// and a refusal answers <see cref="HyperVResult.Refused"/> without creating the VM. The staging folder is deleted
    /// afterwards.
    /// </summary>
    public const string ImportVm = "import-vm";

    /// <summary>Deletes the staging folder <see cref="HyperVCommand.Path"/> (<see cref="HyperVGuestStateFiles.IsStagingFolder"/>); gone already is fine.</summary>
    public const string DropStaging = "drop-staging";
}

/// <summary>The states <see cref="HyperVOps.SetState"/> takes.</summary>
public static class HyperVStates
{
    public const string Start = "start";

    /// <summary>A clean shutdown through the guest's integration service.</summary>
    public const string Shutdown = "shutdown";

    public const string TurnOff = "turn-off";

    /// <summary>Removes the VM (<c>DestroySystem</c>); its disk files stay.</summary>
    public const string Remove = "remove";

    /// <summary>
    /// Deletes the VM: its checkpoints are removed (merged into the disks), then the VM, then its disk files. For a VM a
    /// restore replaced, when asked to delete it.
    /// </summary>
    public const string Delete = "delete";
}

/// <summary>A command for the Hyper-V module of a host agent; which fields are set depends on <see cref="Op"/>.</summary>
public sealed record HyperVCommand
{
    public required string Op { get; init; }

    /// <summary>The VM's id (<c>Msvm_ComputerSystem.Name</c>, a GUID).</summary>
    public string? VmId { get; init; }

    public string? SnapshotId { get; init; }

    public string? ReferencePointId { get; init; }

    /// <summary>query-changes: the frozen file to ask.</summary>
    public string? Path { get; init; }

    public string? RctId { get; init; }

    /// <summary>query-changes: the virtual size of the disk; read-file: how many bytes to read.</summary>
    public long? Length { get; init; }

    /// <summary>read-file, write-file: where in the file.</summary>
    public long? Offset { get; init; }

    /// <summary>write-file: the bytes to write (base64 in JSON).</summary>
    public byte[]? Data { get; init; }

    /// <summary>restore-guest-state: give the VM a new local key protector and a new vTPM around the restored guest state.</summary>
    public bool? NewKeyProtector { get; init; }

    /// <summary>checkpoint: 1 application-consistent (falls back to 2 when refused), 2 crash-consistent.</summary>
    public int? Consistency { get; init; }

    /// <summary>checkpoint: the name the checkpoint gets, so that the orphan scan knows it as ours.</summary>
    public string? Name { get; init; }

    public HyperVVmDefinition? Define { get; init; }

    public string? State { get; init; }

    /// <summary>The instant-* operations: which instant recovery, and for a presentation its folder and disks.</summary>
    public HyperVInstant? Instant { get; init; }
}

/// <summary>The answer to a <see cref="HyperVCommand"/>; only the parts of its operation are set.</summary>
public sealed record HyperVResult
{
    public HyperVHostFacts? Host { get; init; }

    public IReadOnlyList<HyperVVm>? Vms { get; init; }

    public HyperVCheckpoint? Checkpoint { get; init; }

    public HyperVChanges? Changes { get; init; }

    public HyperVReferencePoint? ReferencePoint { get; init; }

    public IReadOnlyList<HyperVArtifact>? Artifacts { get; init; }

    /// <summary>define-vm: the new VM's id.</summary>
    public string? VmId { get; init; }

    /// <summary>define-vm: what Hyper-V warned about while creating the VM (such as a cluster role's issues and its report file).</summary>
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>make-folder: the folder created.</summary>
    public string? Path { get; init; }

    /// <summary>remove-checkpoint: the merge into the checkpoint's files still runs (Hyper-V finishes it in the background).</summary>
    public bool? Pending { get; init; }

    /// <summary>The instant-* operations: the instant recovery's disks and its move.</summary>
    public HyperVInstant? Instant { get; init; }

    /// <summary>guest-state: the recovery checkpoint's files.</summary>
    public HyperVGuestState? GuestState { get; init; }

    /// <summary>read-file: the bytes read (base64 in JSON); fewer than asked at the end of the file.</summary>
    public byte[]? Data { get; init; }

    /// <summary>
    /// import-vm: why the VM was not imported because the host cannot start it with the original's key protector (Hyper-V's
    /// own message from the test start); null when it was imported.
    /// </summary>
    public string? Refused { get; init; }

    /// <summary>
    /// import-vm: the test start of the copy failed for another reason than its key protector (Hyper-V's message, e.g. too
    /// little memory). The VM was imported anyway, without the key protector having been checked.
    /// </summary>
    public string? TestStartFailed { get; init; }
}

/// <summary>
/// The files of a recovery checkpoint that hold the VM's guest state (spike H6): <c>Snapshots\&lt;checkpoint id&gt;</c> with
/// the extensions <c>.vmcx</c>, <c>.vmgs</c> and <c>.vmrs</c>, read read-only while the VM runs.
/// </summary>
/// <param name="Configuration">The checkpoint's configuration (<c>.vmcx</c>; with a vTPM it holds the key protector).</param>
/// <param name="GuestState">The checkpoint's guest state file (<c>.vmgs</c>: UEFI variables and the vTPM's contents).</param>
/// <param name="RuntimeState">The checkpoint's runtime state (<c>.vmrs</c>; small without memory), if it has one.</param>
/// <param name="Tpm">The VM has a vTPM.</param>
public sealed record HyperVGuestState(string Configuration, string GuestState, string? RuntimeState, bool Tpm)
{
    /// <summary>Each file with its size and SHA-256, as the agent's module read them.</summary>
    public IReadOnlyList<HyperVHostFile>? Files { get; init; }
}

/// <summary>A file on a host, its size and its SHA-256 (lower-case hex).</summary>
public sealed record HyperVHostFile(string Path, long SizeBytes, string Sha256);

/// <summary>The answer of an import: the new VM and what Hyper-V warned about, or why the host refused to start it.</summary>
public sealed record HyperVImported(string? VmId, IReadOnlyList<string> Warnings, string? Refused = null, string? TestStartFailed = null);

/// <summary>
/// The guest state files a host agent reads and writes (spec 2026-12-14-1553, D): which files, where staged files go,
/// and the size of the pieces they travel in.
/// </summary>
public static class HyperVGuestStateFiles
{
    /// <summary>The prefix of a staging folder's name: the files a restore writes before Hyper-V imports or uses them.</summary>
    public const string StagingPrefix = "backdafuckup-guest-state";

    /// <summary>The folder in a staging folder that holds the files (as Hyper-V keeps a configuration).</summary>
    public const string ConfigurationFolder = "Virtual Machines";

    /// <summary>
    /// The largest piece read-file answers and write-file takes: in base64 it stays well below an agent message (1 MiB).
    /// </summary>
    public const int PieceBytes = 512 * 1024;

    /// <summary>The largest guest state file taken: a <c>.vmgs</c> is 4 MiB, a checkpoint's <c>.vmrs</c> without memory some KiB.</summary>
    public const long MostBytes = 64L << 20;

    private static readonly string[] Extensions = [".vmcx", ".vmgs", ".vmrs"];

    /// <summary>Whether <paramref name="path"/> names a configuration, guest state or runtime state file.</summary>
    public static bool IsGuestStateFile(string path)
    {
        var name = Leaf(path);
        var dot = name.LastIndexOf('.');
        return dot > 0 && Extensions.Contains(name[dot..], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="path"/> is a staging folder (its name starts with <see cref="StagingPrefix"/>).</summary>
    public static bool IsStagingFolder(string path) => Leaf(path).StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="path"/> is a guest state file in the <see cref="ConfigurationFolder"/> of a staging folder.</summary>
    public static bool IsStaged(string path) =>
        IsGuestStateFile(path) && Parent(path) is { } folder && string.Equals(Leaf(folder), ConfigurationFolder, StringComparison.OrdinalIgnoreCase)
        && Parent(folder) is { } staging && IsStagingFolder(staging);

    /// <summary>The staging folder of a staged file; null for a file that is not staged.</summary>
    public static string? StagingFolderOf(string path) => IsStaged(path) ? Parent(Parent(path)!) : null;

    /// <summary>The file name of a path with either separator.</summary>
    public static string Leaf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var trimmed = path.TrimEnd('\\', '/');
        return trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];
    }

    private static string? Parent(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        return cut > 0 ? trimmed[..cut] : null;
    }
}

/// <summary>An instant recovery on a host (spec 2026-12-13-2014, Task 8).</summary>
/// <param name="Id">The server's key of it (the VM row of the instant recovery).</param>
public sealed record HyperVInstant(string Id)
{
    /// <summary>The folder of its overlays (instant-present).</summary>
    public string? Folder { get; init; }

    public IReadOnlyList<HyperVInstantDisk>? Disks { get; init; }

    /// <summary>The move: "copying", "copied", "switched" or "failed"; null before it.</summary>
    public string? Move { get; init; }

    /// <summary>Why the move failed.</summary>
    public string? MoveError { get; init; }

    /// <summary>instant-switch: the VM becomes a role of the cluster once it runs from its VHDX files (on a cluster shared volume).</summary>
    public bool? Clustered { get; init; }

    /// <summary>instant-switch: what Hyper-V or the cluster warned about.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }
}

/// <summary>A disk of an instant recovery.</summary>
/// <param name="Key">The restore point's disk key.</param>
public sealed record HyperVInstantDisk(string Key, long SizeBytes)
{
    /// <summary>instant-present: the logical sector size the guest sees (512, or 4096 for a 4Kn disk).</summary>
    public int? SectorSize { get; init; }

    /// <summary>instant-present: the tunnel on which the server serves the restore point's disk (NBD), and its token.</summary>
    public Guid? StreamId { get; init; }

    public string? Token { get; init; }

    /// <summary>The host's number of the presented disk (the VM's pass-through disk).</summary>
    public int? DiskNumber { get; init; }

    /// <summary>Whether the disk reads from the server now.</summary>
    public bool? Connected { get; init; }

    public long? FetchedBytes { get; init; }

    public long? OverlayBytes { get; init; }

    /// <summary>The move: the VHDX file and how much of the disk is in it.</summary>
    public string? Vhdx { get; init; }

    /// <summary>instant-move: the areas of the restore point's disk that hold data (the rest reads as zeros); null: all of it.</summary>
    public IReadOnlyList<HyperVRange>? Allocated { get; init; }

    public long? CopiedBytes { get; init; }
}

/// <summary>A Hyper-V host as its agent reports it (in the hello and in the inventory).</summary>
/// <param name="ComputerName">The NetBIOS name ("HV01").</param>
/// <param name="Fqdn">The DNS name with the primary suffix ("hv01.example.test"), or the computer name without one.</param>
/// <param name="Cluster">The failover cluster the host is a node of; null for a standalone host.</param>
/// <param name="Volumes">The host's own volumes with a drive letter (NTFS, ReFS), where restored VMs can go.</param>
/// <param name="Switches">The names of the host's virtual switches.</param>
public sealed record HyperVHostFacts(
    string ComputerName, string Fqdn, string OsVersion, HyperVClusterFacts? Cluster, IReadOnlyList<HyperVSharedVolume>? Volumes = null, IReadOnlyList<string>? Switches = null)
{
    /// <summary>Whether <paramref name="address"/> (a connection's address) names this host or its cluster.</summary>
    public bool Answers(string address)
    {
        var a = address.Trim().TrimEnd('.');
        string?[] names = [ComputerName, Fqdn, Cluster?.Name, Cluster?.Fqdn];
        return names.Any(n => n is not null && (Same(a, n) || (!a.Contains('.', StringComparison.Ordinal) && Same(a, n.Split('.')[0]))));

        static bool Same(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>The failover cluster of a host: its name, nodes and cluster shared volumes.</summary>
public sealed record HyperVClusterFacts(string Name, string Fqdn, IReadOnlyList<string> Nodes, IReadOnlyList<HyperVSharedVolume> SharedVolumes);

/// <summary>A cluster shared volume, by its path on every node ("C:\ClusterStorage\Volume1").</summary>
public sealed record HyperVSharedVolume(string Name, string Path, long SizeBytes, long FreeBytes);

/// <summary>A VM on a host.</summary>
/// <param name="Id">The VM id (GUID, <c>Msvm_ComputerSystem.Name</c>).</param>
/// <param name="State">"running", "off", "saved", "paused" or "other".</param>
/// <param name="BiosGuid">The SMBIOS UUID the guest sees (matches our guest agent to the VM).</param>
/// <param name="OwnerNode">In a cluster: the node that owns the VM's role; null for a VM that is not clustered.</param>
/// <param name="VssIntegration">Whether the guest's backup (VSS) integration service is on and answers.</param>
/// <param name="MemoryMinimumBytes">With dynamic memory: its minimum; null in restore points of older versions.</param>
/// <param name="MemoryMaximumBytes">With dynamic memory: its maximum; null in restore points of older versions.</param>
public sealed record HyperVVm(
    string Id, string Name, string State, int Generation, string ConfigurationVersion, int ProcessorCount, long MemoryBytes, bool DynamicMemory,
    bool SecureBoot, string? SecureBootTemplateId, string? BiosGuid, string ConfigurationPath, bool Clustered, string? OwnerNode, bool VssIntegration,
    IReadOnlyList<HyperVDisk> Disks, IReadOnlyList<HyperVNic> Nics, string? Notes, long? MemoryMinimumBytes = null, long? MemoryMaximumBytes = null);

/// <summary>A disk drive of a VM.</summary>
/// <param name="Key">The stable key from controller and slot ("scsi0:1", "ide0:0").</param>
/// <param name="Kind">"vhdx", "vhd", "passthrough" or "dvd".</param>
/// <param name="Path">The VHD(X) the VM writes to now (a checkpoint's AVHDX while one exists); null for pass-through disks.</param>
/// <param name="DiskId">The virtual disk id of the VHDX (stays the same across checkpoints).</param>
/// <param name="LogicalSectorSize">The sector size the guest sees (512 or 4096): a restored disk gets the same, or its partition table is not found.</param>
public sealed record HyperVDisk(
    string Key, string ControllerType, int Controller, int Location, string Kind, string? Path, long VirtualSize, string? DiskId, int LogicalSectorSize = 512, int PhysicalSectorSize = 4096);

/// <summary>A network adapter of a VM.</summary>
/// <param name="Addresses">The guest's IP addresses on it, as its integration services report them.</param>
/// <param name="DeviceId">
/// The adapter's device id (the first of its WMI <c>VirtualSystemIdentifiers</c>, lower case without braces): the guest knows
/// the adapter by it, with its settings such as a static IP address. Null in metadata from before it was backed up.
/// </param>
public sealed record HyperVNic(string Name, string Mac, string? SwitchName, int? VlanId, IReadOnlyList<string>? Addresses = null, string? DeviceId = null);

/// <summary>A recovery checkpoint made for a backup.</summary>
/// <param name="Consistency">1 application-consistent, 2 crash-consistent (what was asked for and given).</param>
/// <param name="Warning">Why the checkpoint is less than asked for (no VSS integration service in the guest), or null.</param>
public sealed record HyperVCheckpoint(string SnapshotId, int Consistency, string? Warning, IReadOnlyList<HyperVFrozenDisk> Disks);

/// <summary>A disk of a checkpoint: its frozen file (read and queried while the checkpoint exists) and RCT state.</summary>
/// <param name="Chain">The frozen file and its differencing parents, leaf first.</param>
/// <param name="RctId">The most recent RCT id of the frozen file: the id the reference point will get.</param>
public sealed record HyperVFrozenDisk(string Key, IReadOnlyList<string> Chain, long VirtualSize, string DiskId, bool Tracking, string? RctId)
{
    /// <summary>safety-checkpoint: the file the VM uses after the checkpoint (the new differencing file a rollback writes into).</summary>
    public string? Current { get; init; }
}

/// <summary>The answer of query-changes.</summary>
/// <param name="NoData">The id is unknown to the disk's change tracking (0xC03A0030): read everything.</param>
public sealed record HyperVChanges(IReadOnlyList<HyperVRange> Ranges, bool NoData);

public sealed record HyperVRange(long Offset, long Length);

/// <summary>
/// A reference point: its id and the RCT ids of its disks (<c>ResilientChangeTrackingIdentifiers</c>). Hyper-V does not
/// say which id belongs to which disk; each equals the <see cref="HyperVFrozenDisk.RctId"/> of a disk of the checkpoint
/// it was made from (spike H1).
/// </summary>
public sealed record HyperVReferencePoint(string Id, IReadOnlyList<string> RctIds);

/// <summary>A recovery checkpoint ("snapshot") or reference point ("reference-point") on a host.</summary>
/// <param name="RctIds">A reference point's RCT ids (how a released change token finds it); null for a checkpoint.</param>
public sealed record HyperVArtifact(string Kind, string Id, string VmId, string Name, DateTimeOffset? Created, IReadOnlyList<string>? RctIds = null)
{
    public const string Snapshot = "snapshot";

    public const string ReferencePoint = "reference-point";
}

/// <summary>A VM to create (a restore).</summary>
/// <param name="Path">The folder of the VM's configuration (a CSV path in a cluster).</param>
/// <param name="Disks">Disks by key ("scsi0:0"), each a VHDX already written.</param>
/// <param name="Clustered">Add the VM to the host's cluster as a highly available role.</param>
public sealed record HyperVVmDefinition(
    string Name, string Path, int Generation, int ProcessorCount, long MemoryBytes, bool SecureBoot, string? SecureBootTemplateId,
    IReadOnlyList<HyperVDiskDefinition> Disks, IReadOnlyList<HyperVNicDefinition> Nics, bool Clustered, string? Notes)
{
    /// <summary>The BIOS GUID the VM gets (a restore to the original location keeps the backed-up VM's); null: a new one.</summary>
    public string? BiosGuid { get; init; }

    /// <summary>Whether the NICs start connected to their switch; false: created without a switch.</summary>
    public bool ConnectNics { get; init; } = true;

    /// <summary>Dynamic memory with <see cref="MemoryBytes"/> at the start, between these bounds (null: Hyper-V's defaults).</summary>
    public bool DynamicMemory { get; init; }

    public long? MemoryMinimumBytes { get; init; }

    public long? MemoryMaximumBytes { get; init; }
}

/// <param name="DiskNumber">A pass-through disk: the host's disk with this number instead of the file at <paramref name="Path"/> (instant recovery).</param>
public sealed record HyperVDiskDefinition(string Key, string ControllerType, int Controller, int Location, string Path, int? DiskNumber = null);

/// <param name="SwitchName">The virtual switch to connect to; null leaves the NIC unconnected.</param>
/// <param name="DeviceId">The device id to give the adapter (<see cref="HyperVNic.DeviceId"/>), so that the guest finds its own adapter again; null for a new one.</param>
public sealed record HyperVNicDefinition(string Name, string? Mac, string? SwitchName, int? VlanId, string? DeviceId = null);

/// <summary>A new VHDX for a host agent to write (a restore): its size, id and geometry.</summary>
public sealed record VhdxCreateRequest(long VirtualSize, Guid DiskId, int LogicalSectorSize = 512, int PhysicalSectorSize = 4096);

/// <summary>A connected host agent with the Hyper-V capability.</summary>
public sealed record HyperVHostAgent(Guid ProxyId, string ProxyName, HyperVHostFacts Host)
{
    /// <summary>What its agent can do besides (<see cref="Proxies.ProxyCapabilities"/>), as its hello named it.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public bool Can(string capability) => Capabilities.Contains(capability, StringComparer.Ordinal);
}

/// <summary>
/// The host agents as the Hyper-V provider uses them: which hosts are connected, their Hyper-V module, and VHDX files
/// opened on a host for reading or writing (served through the agent's tunnels like a hot-added disk).
/// </summary>
public interface IHyperVHosts
{
    IReadOnlyList<HyperVHostAgent> Hosts();

    /// <summary>Runs <paramref name="command"/> on the host; a failure there throws with the host's message.</summary>
    Task<HyperVResult> RunAsync(Guid proxyId, HyperVCommand command, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a VHDX on the host: read-only with its differencing parents (<paramref name="create"/> null), or a new one
    /// to write (it must not exist). Disposing closes it; a written file is completed first.
    /// </summary>
    Task<IProxyDisk> OpenFileAsync(Guid proxyId, string path, VhdxCreateRequest? create, CancellationToken cancellationToken);

    /// <summary>Opens an existing VHDX on the host to write into in place (a quick rollback); disposing makes the writes durable.</summary>
    Task<IProxyDisk> UpdateFileAsync(Guid proxyId, string path, CancellationToken cancellationToken);

    /// <summary>
    /// A tunnel the host agent is to open itself (instant recovery: the server serves a disk on it): its stream id and token
    /// go into the command that tells the agent; <see cref="HyperVTunnel.Stream"/> completes once it connected.
    /// </summary>
    HyperVTunnel ExpectTunnel(Guid proxyId);
}

/// <summary>A tunnel a host agent opens to the server; <see cref="Forget"/> drops it when it is not needed any more (not opened).</summary>
public sealed record HyperVTunnel(Guid StreamId, string Token, Task<Stream> Stream, Action Forget);

/// <summary>
/// The change token of a Hyper-V disk: its RCT id at the backup, its size then and the reference point its checkpoint
/// became (<c>"{rctId}|{size}|{referencePointId}"</c>). Changes are asked by the RCT id; a released token removes the
/// reference point it names. A disk nobody wrote to keeps its RCT id over backups (a VM that is off), so the RCT id
/// alone does not tell its reference points apart. The checkpoint becomes a reference point only after the restore point
/// is committed: the restore point's manifest keeps the token without it, and so do tokens of older versions and of a
/// conversion that was put off (<c>"{rctId}|{size}"</c>); those find their reference points by the RCT id.
/// </summary>
public static class HyperVTokens
{
    public const string Kind = "hyperv-rct";

    /// <summary>The parts of a token; null for a value that is not one.</summary>
    public static ChangeTokenValue? Parse(string value)
    {
        var parts = (value ?? string.Empty).Split('|', 3);
        return parts.Length is 2 or 3 && parts[0].StartsWith("rct", StringComparison.OrdinalIgnoreCase)
               && long.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size)
               && (parts.Length == 2 || parts[2].Length > 0)
            ? new ChangeTokenValue(parts[0], size, parts.Length == 3 ? parts[2] : null)
            : null;
    }

    /// <param name="referencePointId">The reference point the checkpoint became; null before the conversion.</param>
    public static string Format(string rctId, long size, string? referencePointId = null) =>
        referencePointId is { Length: > 0 }
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{rctId}|{size}|{referencePointId}")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{rctId}|{size}");

    /// <summary>
    /// The change-tracking file an RCT id belongs to (<c>rctX:&lt;guid&gt;</c> without the sequence number): ids of different
    /// files never compare (the disk was replaced, or tracking started over).
    /// </summary>
    public static string? Epoch(string rctId)
    {
        var colon = rctId.LastIndexOf(':');
        return colon > 0 ? rctId[..colon] : null;
    }

    /// <param name="ReferencePointId">The reference point the backup's checkpoint became; null in a token written before the conversion.</param>
    public sealed record ChangeTokenValue(string RctId, long Size, string? ReferencePointId = null);
}
