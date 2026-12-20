using System.Text.Json;
using System.Text.Json.Serialization;
using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.Core.Repository;

public enum RestorePointKind
{
    Full,
    Incremental,
}

public enum DiskBackupMode
{
    Full,
    Cbt,

    /// <summary>
    /// The source read all data in use and named each chunk by its hash; only chunks unknown to the previous restore point
    /// and the repository were sent (computers without changed block tracking).
    /// </summary>
    HashCompare,
}

/// <summary>
/// The commit record of a restore point (<c>manifest.json</c>). A restore point exists exactly when its manifest
/// exists. Every manifest references complete chunk indexes, so each restore point is restorable on its own.
/// </summary>
// Members added after the first manifests coalesce null in their init: the JSON source generator sets a member missing
// from an older manifest to null (it initialises every member of a type with required members), not to its default.
public sealed record RestorePointManifest
{
    /// <summary>The newest format this version reads.</summary>
    public const int CurrentFormatVersion = FileTreeFormatVersion;

    /// <summary>Restore points without file trees: readable by every version.</summary>
    public const int BaseFormatVersion = 1;

    /// <summary>
    /// Restore points with file trees (<see cref="FileTrees"/>). Older versions refuse them, so their garbage collection
    /// and verification never miss the trees' chunks.
    /// </summary>
    public const int FileTreeFormatVersion = 2;

    /// <summary>Set at commit: <see cref="FileTreeFormatVersion"/> with file trees, else <see cref="BaseFormatVersion"/>.</summary>
    public int FormatVersion { get; init; } = BaseFormatVersion;

    public required Guid RestorePointId { get; init; }

    public required Guid RepositoryId { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>In a repository with Object Lock: the restore point cannot be deleted before this (set at commit).</summary>
    public DateTimeOffset? ImmutableUntilUtc { get; init; }

    public required RestorePointKind Kind { get; init; }

    /// <summary>"crash" or "application" (guest frozen through the agent while the snapshot was taken).</summary>
    public string Consistency { get; init => field = value ?? "crash"; } = "crash";

    /// <summary>Why a backup with guest processing is only crash-consistent.</summary>
    public string? ConsistencyReason { get; init; }

    /// <summary>
    /// Whether the consistency is worse than the job's guest processing promises: the guest could not be frozen, a SQL Server
    /// snapshot left databases out, or the disks were captured one after another. The note of a SQL Server snapshot that
    /// recorded every database is no warning. Null in manifests from before it was recorded:
    /// <see cref="RestorePointConsistency.IsWarning"/> decides then.
    /// </summary>
    public bool? ConsistencyWarning { get; init; }

    /// <summary>What the guest contained (volumes, VSS writers, SQL databases), as reported by the agent.</summary>
    public ManifestBlob? Guest { get; init; }

    /// <summary>Number of SQL Server databases in <see cref="Guest"/>; null in manifests written before it was recorded.</summary>
    public int? SqlDatabaseCount { get; init; }

    /// <summary>
    /// The user databases of <see cref="SqlDatabaseCount"/> (not master, model, msdb, tempdb); null in manifests from before
    /// it was recorded.
    /// </summary>
    public int? SqlUserDatabaseCount { get; init; }

    /// <summary>
    /// Of <see cref="SqlUserDatabaseCount"/>, the databases that are application-consistent (VSS with SQL Server's writer, or
    /// a SQL Server snapshot that recorded them). Only valid together with <see cref="SqlUserDatabaseCount"/>.
    /// </summary>
    public int? SqlConsistentCount { get; init; }

    /// <summary>Whether the VM was a domain controller (its directory facts are in <see cref="Guest"/>); null in older manifests.</summary>
    public bool? DomainController { get; init; }

    /// <summary>The disks were read from storage-array snapshots instead of the VM snapshot; null for the normal path.</summary>
    public ArraySnapshotInfo? ArraySnapshot { get; init; }

    /// <summary>The DNS name of the domain controller's domain ("" if the agent could not read it).</summary>
    public string? AdDomain { get; init; }

    /// <summary>The VSS documents of the guest (SQL Server writer metadata, Backup Components Document), if any.</summary>
    public ManifestBlob? VssDocuments { get; init; }

    /// <summary>The SQL Server snapshot (recorded databases and their <c>.bkm</c>), if the guest was frozen that way.</summary>
    public ManifestBlob? SqlSnapshot { get; init; }

    /// <summary>Informational only: the restore point whose indexes were reused for unchanged chunks.</summary>
    public Guid? BaseRestorePointId { get; init; }

    public ManifestJob? Job { get; init; }

    /// <summary>
    /// For a copy made by a backup copy job: the copy job and the restore point it copied (<see cref="Job"/> is then
    /// null; the copy belongs to no backup job). Null for everything else.
    /// </summary>
    public ManifestCopy? Copy { get; init; }

    public required ManifestSource Source { get; init; }

    public required VmDescriptor Vm { get; init; }

    public ManifestBlob? Metadata { get; init; }

    public required ManifestChunking Chunking { get; init; }

    public required IReadOnlyList<ManifestDisk> Disks { get; init; }

    /// <summary>Disks of the VM that were deliberately not backed up; a restore of the VM creates them empty.</summary>
    public IReadOnlyList<ManifestExcludedDisk> ExcludedDisks { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The RAM image of a snapshot with memory (key <c>memory</c>), stored like a disk but not a disk of the VM; null without
    /// memory. A restore that resumes the VM uploads it as the VM's suspend image.
    /// </summary>
    public ManifestDisk? Memory { get; init; }

    /// <summary>The metadata of the snapshot with memory itself (Xen: export_metadata of the checkpoint), for a resume.</summary>
    public ManifestBlob? MemoryMetadata { get; init; }

    /// <summary>
    /// The disks as <see cref="MemoryMetadata"/> names them: disk key (of <see cref="Disks"/> and <see cref="ExcludedDisks"/>)
    /// → the disk's id in the snapshot with memory. A resume maps these ids to the restored disks. Null without memory, and
    /// in restore points with memory from before resume existed (they cannot be resumed).
    /// </summary>
    public IReadOnlyDictionary<string, string>? MemoryDiskIds { get; init; }

    /// <summary>For a Kubernetes namespace (the "VM" of the restore point): the cluster, its volumes and the hooks; null for VMs.</summary>
    public KubernetesNamespaceDescriptor? Kubernetes { get; init; }

    /// <summary>
    /// Volumes backed up file by file (spec 2026-11-12-1952-kubernetes-file-level-volumes): Kubernetes volumes without CSI
    /// snapshots, and pod volumes without a PVC. Their chunks are referenced through their listings, not through
    /// <see cref="AllImages"/>.
    /// </summary>
    public IReadOnlyList<ManifestFileTree> FileTrees { get; init => field = value ?? []; } = [];

    /// <summary>The disks and, with memory, the RAM image: everything whose chunks the restore point references.</summary>
    [JsonIgnore]
    public IEnumerable<ManifestDisk> AllImages => Memory is null ? Disks : Disks.Append(Memory);
}

/// <summary>
/// A Kubernetes namespace as it was backed up. Its objects are the restore point's <see cref="RestorePointManifest.Metadata"/>
/// (one JSON object per line); its volumes with data are the disks (key = the PVC's name).
/// </summary>
public sealed record KubernetesNamespaceDescriptor
{
    /// <summary>The cluster's API address.</summary>
    public required string Cluster { get; init; }

    public required string Namespace { get; init; }

    /// <summary>
    /// The cluster-scoped objects of a whole-cluster job's run, not a namespace (<see cref="Namespace"/> is then
    /// <c>@cluster</c>): restored by a cluster restore before the run's namespaces.
    /// </summary>
    public bool ClusterScope { get; init; }

    public string? NamespaceUid { get; init; }

    public string? KubernetesVersion { get; init; }

    /// <summary>The objects in the metadata blob.</summary>
    public int ObjectCount { get; init; }

    /// <summary>Every PVC of the namespace: how its data was backed up, or why only its objects were.</summary>
    public IReadOnlyList<KubernetesVolumeRecord> Volumes { get; init => field = value ?? []; } = [];

    /// <summary>The hooks that ran in pods before and after the snapshots.</summary>
    public IReadOnlyList<KubernetesHookRecord> Hooks { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The volumes of the namespace's running pods that are not PVCs (emptyDir, hostPath, NFS or CSI mounted directly): whether
    /// their data was backed up, or why not, and how much there was when usage numbers were available.
    /// </summary>
    public IReadOnlyList<KubernetesPodVolumeRecord> PodVolumes { get; init => field = value ?? []; } = [];

    /// <summary>What the running containers wrote into their own file systems (never backed up), from the usage numbers.</summary>
    public IReadOnlyList<KubernetesContainerWriteRecord> ContainerWrites { get; init => field = value ?? []; } = [];

    /// <summary>Where the usage numbers came from ("Prometheus https://…"); null: none were read.</summary>
    public string? UsageSource { get; init; }

    /// <summary>
    /// The platforms of the cluster at backup time (ids of the platform catalog): what a restore leaves out as made by them.
    /// Null in restore points from before platforms were detected.
    /// </summary>
    public IReadOnlyList<string>? Platforms { get; init; }
}

/// <param name="DataPath"><c>snapshot</c> (the data is the disk <paramref name="DiskKey"/>) or <c>objects-only</c> (see <paramref name="Reason"/>).</param>
/// <param name="DiskKey">The disk with the volume's data (read through a snapshot); null without.</param>
/// <param name="TreeKey">The file tree with the volume's files (read file by file); null without.</param>
public sealed record KubernetesVolumeRecord(
    string Claim, string DataPath, string? Reason, string? StorageClass, string? Driver, string? SnapshotClass, long SizeBytes, string VolumeMode, string? DiskKey,
    string? TreeKey = null)
{
    /// <summary>Whether the restore point holds the volume's data (as a disk or as files), not only its objects.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasData => DiskKey is not null || TreeKey is not null;
}

/// <summary>A volume of a running pod that is not a PVC.</summary>
/// <param name="Workload">The pod's controller ("Deployment web"), or "Pod name" without one.</param>
/// <param name="Kind"><c>emptyDir</c>, <c>emptyDir-memory</c> (tmpfs), <c>hostPath</c>, <c>nfs</c>, <c>csi</c> or another volume type mounted directly.</param>
/// <param name="Source">Where it lives: the hostPath's path, the NFS export, the CSI driver; null for an emptyDir.</param>
/// <param name="OptIn">Why its data was asked for: <c>job</c> (the job's switch), <c>annotation</c> (<c>backup.velero.io/backup-volumes</c>); null: not asked for.</param>
/// <param name="Platform">The platform that puts it into pods (a sidecar's volume, not the workload's data), or null.</param>
/// <param name="UsedBytes">Its data from the usage numbers; null: not known.</param>
/// <param name="SizeLimitBytes">An emptyDir's sizeLimit; null: none.</param>
/// <param name="TreeKey">The file tree with its files; null: not backed up (see <paramref name="Reason"/>).</param>
public sealed record KubernetesPodVolumeRecord(
    string Pod, string Workload, string Volume, string Kind, string? Source, string? OptIn, string? Platform, long? UsedBytes, long? SizeLimitBytes, string? TreeKey, string? Reason);

/// <summary>A running container and what it wrote into its own file system (its writable layer), from the usage numbers.</summary>
/// <param name="LayerBytes">The data in its writable layer; null: not known.</param>
/// <param name="WriteBytesPerSecond">How fast it writes to local disks over the last hour (its writable layer, emptyDirs, block PVCs); null: not known.</param>
public sealed record KubernetesContainerWriteRecord(string Pod, string Workload, string Container, long? LayerBytes, double? WriteBytesPerSecond);

/// <param name="Phase"><c>pre</c> (before the snapshots) or <c>post</c>.</param>
public sealed record KubernetesHookRecord(string Phase, string Pod, string Container, string Command, int? ExitCode, string? Error, double Seconds);

/// <summary>A disk that was left out of the backup (e.g. marked [NOBAK]): what is needed to create it empty again.</summary>
/// <param name="Reason">
/// Why: <see cref="Hypervisor.DiskExclusions"/> (the job, the [NOBAK] marker, a disk the platform cannot back up); null in
/// restore points from before it was recorded.
/// </param>
public sealed record ManifestExcludedDisk(
    string Key,
    string SourceDiskId,
    string Name,
    long CapacityBytes,
    bool Bootable,
    string? StorageId,
    string? StorageName,
    string? Reason = null);

public sealed record ManifestJob(Guid Id, string Name);

/// <summary>A copy's origin: the copy job that made it and the restore point (of which backup job) it copied.</summary>
public sealed record ManifestCopy(Guid CopyJobId, string CopyJobName, Guid SourceRestorePointId, ManifestJob? SourceJob);

public sealed record ManifestSource(
    HypervisorKind Provider,
    string PlatformId,
    string VmId,
    string VmName,
    string? SnapshotId);

public sealed record ManifestBlob(string File, string Sha256, long Length, string Format);

public sealed record ManifestChunking(int ChunkSize, string Hash, string Compression);

public sealed record ManifestDisk
{
    public required string Key { get; init; }

    public required string SourceDiskId { get; init; }

    public required string Name { get; init; }

    public required long CapacityBytes { get; init; }

    public bool Bootable { get; init; }

    public string? StorageId { get; init; }

    public string? StorageName { get; init; }

    public required ManifestIndexRef Index { get; init; }

    public ChangeToken? ChangeToken { get; init; }

    public required DiskBackupStats Stats { get; init; }
}

public sealed record ManifestIndexRef(string File, string Sha256, long ChunkCount);

/// <summary>A volume backed up file by file: its root listing (<c>tree-&lt;key&gt;.idx</c>), the root folder's own meta, and counts.</summary>
public sealed record ManifestFileTree
{
    /// <summary>The volume: a PVC's name, or <c>pod/&lt;pod&gt;/&lt;volume&gt;</c> for a pod volume without a PVC.</summary>
    public required string Key { get; init; }

    public required string Name { get; init; }

    /// <summary>"pvc" or "pod-volume".</summary>
    public string Kind { get; init => field = value ?? "pvc"; } = "pvc";

    /// <summary>How it was read: "shadow-pv" (a read-only copy of its PV) or "node-agent".</summary>
    public string Reader { get; init => field = value ?? "shadow-pv"; } = "shadow-pv";

    /// <summary>The root listing's chunks (its length is the index's size).</summary>
    public required ManifestIndexRef Index { get; init; }

    public required long RootLength { get; init; }

    /// <summary>The root folder's permissions, owner and time; 0755 owned by root for trees written before they were kept.</summary>
    public FileTreeRootMeta Root { get; init; } = new(0b111_101_101, 0, 0, 0); // 0755

    public FileTreeStats Stats { get; init => field = value ?? new(); } = new();

    /// <summary>The restore point whose tree unchanged files were taken from (their chunks, not the restore point itself).</summary>
    public Guid? BaseRestorePointId { get; init; }

    /// <summary>How the reader told changed files from unchanged ones; null for trees of readers that keep no stamps.</summary>
    public ManifestChangeDetection? ChangeDetection { get; init; }

    /// <summary>When a run last read every file of this tree (none taken over); null if unknown (trees written before it was kept).</summary>
    public DateTimeOffset? AllReadUtc { get; init; }
}

/// <summary>
/// How a tree's files were compared with the previous run (spec 2026-12-04-1144-folder-change-detection): the kind of their
/// stamps (<c>ntfs-record-v1</c>, <c>usn-v1</c>, or empty: size and times only) and the volume's identity they hold for. A
/// later run compares stamps only with a tree of the same kind and identity.
/// </summary>
public sealed record ManifestChangeDetection(string Kind, string Identity);

/// <summary>The root folder of a file tree: mode, owner and modification time (nanoseconds since 1970).</summary>
public sealed record FileTreeRootMeta(int Mode, long Uid, long Gid, long MtimeNs);

public sealed record FileTreeStats
{
    public long Files { get; init; }

    public long Directories { get; init; }

    public long Bytes { get; init; }

    /// <summary>Entries not read (permission denied, vanished, …).</summary>
    public long Issues { get; init; }

    public long ChangedWhileRead { get; init; }

    /// <summary>Files taken from the base tree without reading them (unchanged).</summary>
    public long UnchangedFiles { get; init; }

    /// <summary>The content bytes of those files.</summary>
    public long UnchangedBytes { get; init; }

    /// <summary>Bytes of file content read in this run.</summary>
    public long ReadBytes { get; init; }

    /// <summary>Bytes the repository stored new for this tree (compressed; chunks it had already are not counted).</summary>
    public long NewStoredBytes { get; init; }
}

public sealed record DiskBackupStats
{
    public DiskBackupMode Mode { get; init; }

    public string? FullReason { get; init; }

    public long ReadBytes { get; init; }

    public long ChangedChunks { get; init; }

    public long NewChunks { get; init; }

    public long NewStoredBytes { get; init; }

    public long ZeroChunks { get; init; }

    public long UnchangedChunks { get; init; }

    /// <summary>Transport the disk was read with ("nbd", "http-export-vhd", ...); null in restore points of older versions.</summary>
    public string? Transport { get; init; }

    /// <summary>A disk read from an array snapshot was checked against another reading (null: not checked).</summary>
    public DataMover.DiskVerification? Verification { get; init; }

    /// <summary>Non-zero chunks that were already in the repository (or identical to the previous restore point).</summary>
    public long DedupedChunks { get; init; }

    /// <summary>Uncompressed size of the chunks stored new (compression ratio = NewDataBytes / NewStoredBytes).</summary>
    public long NewDataBytes { get; init; }

    /// <summary>Time the disk transfer took.</summary>
    public double DurationSeconds { get; init; }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RestorePointManifest))]
[JsonSerializable(typeof(RepositoryDescriptor))]
public sealed partial class CoreJsonContext : JsonSerializerContext;

/// <summary>Contents of <c>repo.json</c>, which makes a repository self-describing.</summary>
public sealed record RepositoryDescriptor
{
    /// <summary>One file per chunk under <c>chunks/</c>.</summary>
    public const int LooseFormatVersion = 1;

    /// <summary>Chunks in pack files with an index (<c>packs/</c>, <c>index/</c>); loose chunks stay readable.</summary>
    public const int PackFormatVersion = 2;

    /// <summary>
    /// Packs, with <see cref="Features"/> that an older version must not ignore (encryption, object lock). A repository
    /// without features stays at <see cref="PackFormatVersion"/>, readable by older versions.
    /// </summary>
    public const int FeatureFormatVersion = 3;

    public const int CurrentFormatVersion = PackFormatVersion;

    /// <summary>Contents, chunk ids and names are encrypted (see <see cref="Encryption"/>).</summary>
    public const string EncryptionFeature = "encryption-v1";

    /// <summary>The objects are written with an S3 object lock (repositories on object storage).</summary>
    public const string ObjectLockFeature = "object-lock-v1";

    /// <summary>The features this version knows; a repository naming another one is refused.</summary>
    public static readonly IReadOnlySet<string> KnownFeatures = new HashSet<string>(StringComparer.Ordinal) { EncryptionFeature, ObjectLockFeature };

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    /// <summary>Pack settings; set exactly when the repository is packed (<see cref="IsPacked"/>).</summary>
    public RepositoryPacks? Packs { get; init; }

    /// <summary>Features of format 3 (<see cref="EncryptionFeature"/>, <see cref="ObjectLockFeature"/>); null before.</summary>
    public IReadOnlyList<string>? Features { get; init; }

    /// <summary>How the key of an encrypted repository is found; no key material.</summary>
    public RepositoryEncryption? Encryption { get; init; }

    /// <summary>How long S3 Object Lock keeps what the repository writes (<see cref="ObjectLockFeature"/>).</summary>
    public RepositoryObjectLock? ObjectLock { get; init; }

    /// <summary>Whether chunks are in packs (format 2 and later).</summary>
    [JsonIgnore]
    public bool IsPacked => FormatVersion >= PackFormatVersion;

    /// <summary>Whether the repository names <paramref name="feature"/>.</summary>
    public bool Has(string feature) => Features?.Contains(feature, StringComparer.Ordinal) == true;

    public required Guid RepositoryId { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public required int ChunkSize { get; init; }

    public string Hash { get; init; } = "sha256";

    public required RepositoryCompression Compression { get; init; }
}

public sealed record RepositoryCompression(string Codec, int Level);

/// <summary>
/// The key an encrypted repository needs, and how a key encryption key (KEK) is derived from its passphrase: Argon2id
/// with these parameters. <paramref name="Fingerprint"/> names the KEK like a tape key's; <paramref name="Check"/> is a
/// MAC over the descriptor under the repository's key, so that a wrong key or a changed <c>repo.json</c> is told
/// apart from damaged data.
/// </summary>
public sealed record RepositoryEncryption(string Algorithm, string Fingerprint, string Kdf, int MemoryKiB, int Iterations, int Parallelism, string Salt, string Check)
{
    public const string Aes256Gcm = "aes-256-gcm";
}

/// <param name="TargetSize">Size at which a pack is sealed and the next one begins, in bytes.</param>
public sealed record RepositoryPacks(long TargetSize);

/// <summary>
/// S3 Object Lock of a repository on object storage: every restore point and SQL Server backup, and every pack it uses,
/// cannot be deleted or overwritten for <paramref name="Days"/> after its commit, in <paramref name="Mode"/>
/// (<see cref="Compliance"/>: by nobody; <see cref="Governance"/>: only with the special permission to bypass it).
/// </summary>
public sealed record RepositoryObjectLock(string Mode, int Days)
{
    public const string Compliance = "compliance";
    public const string Governance = "governance";
    public const int MinDays = 1;
    public const int MaxDays = 3650;

    /// <summary>Null when the settings are valid, else why not.</summary>
    public string? Problem() =>
        Mode is not (Compliance or Governance) ? $"Object Lock mode '{Mode}' is unknown (compliance or governance)."
        : Days is < MinDays or > MaxDays ? $"Object Lock days must be between {MinDays} and {MaxDays}, not {Days}."
        : null;

    public override string ToString() => $"{Days} day(s), {Mode}";
}

/// <summary>A backup read from storage-array snapshots: which array and snapshots, how, and how long the VM snapshot lived.</summary>
public sealed record ArraySnapshotInfo
{
    /// <summary>The array's name (e.g. its system name).</summary>
    public required string System { get; init; }

    /// <summary>The array kind, e.g. "AlletraMp".</summary>
    public required string Kind { get; init; }

    /// <summary>The array snapshots the disks were read from.</summary>
    public required IReadOnlyList<string> Snapshots { get; init; }

    public required DateTimeOffset TakenUtc { get; init; }

    /// <summary>"esxi-hotadd", "vmfs" or "lvhd".</summary>
    public required string Method { get; init; }

    /// <summary>How long the VM snapshot existed (it was removed before the disks were read).</summary>
    public TimeSpan? VmSnapshotLifetime { get; init; }
}
