namespace Backdafuckup.Contracts;

public static class ApiHeaders
{
    /// <summary>Required on every state-changing API request (CSRF protection; cannot be set cross-site without CORS).</summary>
    public const string Csrf = "X-BDFU-Request";
}

// ---- Auth / setup ----
public sealed record SetupStatusDto(bool SetupRequired);

public sealed record SetupRequestDto(string SetupToken, string UserName, string Password);

public sealed record LoginRequestDto(string UserName, string Password);

/// <param name="ScopedRoles">Roles the user has on object groups only (SqlPublisher).</param>
public sealed record CurrentUserDto(string UserName, IReadOnlyList<string> Roles, IReadOnlyList<string>? ScopedRoles = null);

/// <summary>What the user's roles on object groups reach: native id of a VM or computer → the highest role on it (Read-only, Restore operator, Operator).</summary>
public sealed record UserScopeDto(IReadOnlyDictionary<string, string> Objects);

/// <summary>What an API token may do.</summary>
public static class ApiTokenScopes
{
    /// <summary>Everything its user may do.</summary>
    public const string Full = "full";

    /// <summary>Read the Prometheus metrics at <c>/metrics</c>, nothing else (the scrape token).</summary>
    public const string Metrics = "metrics";
}

/// <summary>An API token as listed (never the token itself). <see cref="Scope"/>: one of <see cref="ApiTokenScopes"/>.</summary>
public sealed record ApiTokenDto(Guid Id, string Name, string Prefix, DateTimeOffset CreatedUtc, DateTimeOffset? ExpiresUtc, DateTimeOffset? LastUsedUtc, string? LastUsedFrom, string Scope = ApiTokenScopes.Full);

/// <summary>A new API token: a name, the days until it expires (null: it does not expire), and its scope (null: full).</summary>
public sealed record CreateApiTokenDto(string Name, int? ExpiresInDays, string? Scope = null);

/// <summary>The created token: <see cref="Token"/> is shown this once and stored only as a hash.</summary>
public sealed record CreatedApiTokenDto(ApiTokenDto Info, string Token);

/// <summary>The running server: product version (e.g. 0.3.0), the Git commit it was built from, and when.</summary>
/// <param name="Release">Built by the release workflow; a development build does not look for new versions.</param>
public sealed record AboutDto(string Version, string? Commit, DateTimeOffset? BuildUtc, bool Release = false);

/// <summary>
/// The update check (spec 2026-12-08-1342): the newest published release and whether it is newer than the running
/// server. The server only shows it; installing stays a step of its own.
/// </summary>
/// <param name="DevelopmentBuild">Not built by the release workflow: it does not look on its own.</param>
/// <param name="Enabled">The server looks every 6 hours (setting <see cref="UpdateSettingsDto.Check"/>).</param>
/// <param name="LatestNotesHtml">The release's notes as HTML (from Markdown, raw HTML left out).</param>
/// <param name="CheckedUtc">The last check that got an answer.</param>
/// <param name="Error">Why the last check failed; the newest release found before stays.</param>
public sealed record UpdateStatusDto(
    string RunningVersion,
    bool DevelopmentBuild,
    bool Enabled,
    string Repository,
    string? LatestVersion,
    string? LatestName,
    DateTimeOffset? LatestPublishedUtc,
    string? LatestUrl,
    string? LatestNotesHtml,
    bool UpdateAvailable,
    DateTimeOffset? CheckedUtc,
    string? Error);

/// <summary>Settings of the update check.</summary>
/// <param name="Check">Look for new versions on GitHub every 6 hours.</param>
/// <param name="Repository">The GitHub repository as owner/name.</param>
public sealed record UpdateSettingsDto(bool Check, string Repository);

// ---- Connections (pools) ----
public sealed record CertificateDto(
    string HostAddress,
    string Subject,
    string Issuer,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    string SpkiSha256,
    string Sha256Thumbprint,
    bool ValidAgainstSystemCa);

/// <param name="Kind">"XenServer" (default), "Kubernetes" or "VSphere".</param>
public sealed record ProbeRequestDto(string Address, int Port = 443, string Kind = "XenServer");

public sealed record CreateConnectionDto
{
    /// <summary>"XenServer" (default): a pool, with a user name and password. "Kubernetes": a cluster, with a ServiceAccount token as the password. "VSphere": a vCenter, with an SSO user and password.</summary>
    public string Kind { get; init; } = "XenServer";

    public required string DisplayName { get; init; }

    public required string Address { get; init; }

    public int Port { get; init; } = 443;

    public required string UserName { get; init; }

    public required string Password { get; init; }

    /// <summary>Certificates the user confirmed in the trust dialog (SPKI SHA-256 per host address).</summary>
    public List<CertificateDto> TrustedCertificates { get; init; } = [];

    /// <summary>
    /// Kubernetes: the cluster's CA certificate (PEM, the ca.crt of the token secret). The API servers are trusted when
    /// they present a certificate it signed.
    /// </summary>
    public string? CaCertificatePem { get; init; }

    public bool AllowInsecureNbd { get; init; }

    /// <summary>
    /// Kubernetes: "Direct" (default): the server reaches the API server at the address with the token. "Agent": an agent
    /// in the cluster dials out to the server and carries the server's connections to the API server; address, token
    /// and CA are not needed, and the setup manifest of the connection holds the agent and its connect token.
    /// </summary>
    public string Access { get; init; } = "Direct";
}

/// <summary>Returned with HTTP 409 when hosts present certificates the user has not trusted yet.</summary>
public sealed record UntrustedCertificatesDto(string Message, IReadOnlyList<CertificateDto> Certificates);

/// <summary>
/// A connection's new account: after a password change of a pool's or vCenter's user, or a new ServiceAccount token of
/// a Kubernetes cluster. A cluster reached through its agent goes back to direct access with <see cref="Address"/>,
/// <see cref="Port"/> and <see cref="CaCertificatePem"/>.
/// </summary>
public sealed record UpdateConnectionAccountDto
{
    /// <summary>The user (empty for a Kubernetes token).</summary>
    public string UserName { get; init; } = string.Empty;

    /// <summary>The password, or the cluster's ServiceAccount token.</summary>
    public required string Password { get; init; }

    /// <summary>A cluster's API server, when it goes back from its agent to direct access.</summary>
    public string? Address { get; init; }

    public int? Port { get; init; }

    /// <summary>A cluster's CA certificate (PEM): needed for direct access from the agent, optional for a new token.</summary>
    public string? CaCertificatePem { get; init; }
}

public sealed record ConnectionDto(
    Guid Id,
    string Kind,
    string DisplayName,
    string Address,
    int Port,
    string? MasterAddress,
    string? PlatformName,
    string? ProductName,
    string? ProductVersion,
    string Status,
    DateTimeOffset? LastConnectedUtc,
    string? LastError,
    string UserName,
    bool AllowInsecureNbd,
    IReadOnlyList<ConnectionHostDto> Hosts,
    ConnectionAgentDto? Agent = null,
    KubernetesPlatformsDto? Platforms = null,
    KubernetesUsageSourceDto? UsageSource = null);

/// <summary>
/// Where a Kubernetes cluster's usage numbers come from: a Prometheus API with the cluster's storage metrics. Queries left
/// null use <see cref="KubernetesUsageQueries"/>; <c>$namespace</c> and <c>$filter</c> are filled in.
/// </summary>
/// <param name="Username">Basic authentication with the secret; without one the secret is a bearer token.</param>
/// <param name="HasSecret">A password or token is stored (never returned).</param>
/// <param name="CaPem">Trust this CA instead of the system's.</param>
/// <param name="PinnedSpkiSha256">Trust exactly this certificate (trusted after a test showed it).</param>
/// <param name="Filter">Label matchers for a Prometheus of several clusters: <c>cluster="prod"</c>.</param>
public sealed record KubernetesUsageSourceDto(
    string Url, string? Username, bool HasSecret, string? CaPem, string? PinnedSpkiSha256, string? Filter,
    string? PodVolumesQuery, string? ContainerLayersQuery, string? ClaimsQuery, string? ContainerWritesQuery);

/// <summary>Saves (or, with <see cref="Test"/>, only tests) a cluster's usage source.</summary>
/// <param name="Secret">null: keep the stored one; empty: remove it.</param>
public sealed record SaveKubernetesUsageSourceDto(
    string Url, string? Username = null, string? Secret = null, string? CaPem = null, string? PinnedSpkiSha256 = null, string? Filter = null,
    string? PodVolumesQuery = null, string? ContainerLayersQuery = null, string? ClaimsQuery = null, string? ContainerWritesQuery = null);

/// <summary>What a test of a usage source found: the series each query gave, what failed, and a certificate to trust.</summary>
public sealed record KubernetesUsageTestDto(int PodVolumes, int ContainerLayers, int Claims, int ContainerWrites, IReadOnlyList<string> Problems, CertificateDto? Untrusted);

/// <summary>The default queries of a usage source (for the console to show).</summary>
public sealed record KubernetesUsageQueries(string PodVolumes, string ContainerLayers, string Claims, string ContainerWrites);

/// <summary>
/// A Kubernetes cluster's platforms (spec 2026-11-12-1952-kubernetes-platform-profiles): what was detected (with evidence),
/// what was set by hand, those in effect, and the namespaces a whole-cluster job with <c>@platform</c> leaves out.
/// </summary>
public sealed record KubernetesPlatformsDto(
    IReadOnlyList<DetectedPlatformDto> Detected,
    IReadOnlyList<string>? Override,
    IReadOnlyList<KubernetesPlatformDto> Effective,
    string Display,
    IReadOnlyList<PlatformNamespacesDto> Namespaces);

public sealed record DetectedPlatformDto(string Id, string Name, bool Tested, string Evidence);

/// <summary>A platform of the catalog. <see cref="Tested"/>: checked in the lab; otherwise its rules come from <see cref="Sources"/>.</summary>
public sealed record KubernetesPlatformDto(string Id, string Name, string Category, bool Tested, IReadOnlyList<string> Namespaces, string? Notes, IReadOnlyList<string> Sources);

public sealed record PlatformNamespacesDto(string Profile, IReadOnlyList<string> Patterns);

/// <summary>The platforms of a cluster set by hand (catalog ids), or null to detect them again.</summary>
public sealed record SetConnectionPlatformsDto(IReadOnlyList<string>? Override);

/// <summary>The agent of a Kubernetes cluster reached through it (<see cref="CreateConnectionDto.Access"/> "Agent").</summary>
/// <param name="Online">Its control connection to the server is open.</param>
/// <param name="ApiServer">Where it reaches the API server (host:port in the cluster).</param>
public sealed record ConnectionAgentDto(bool Online, string? Version, DateTimeOffset? ConnectedUtc, DateTimeOffset? LastContactUtc, string? Pod, string? Node, string? ApiServer);

public sealed record ConnectionHostDto(string Address, string SpkiSha256, DateTimeOffset TrustedUtc);

public sealed record InventoryItemDto(string Kind, string NativeId, string Name, string? ParentNativeId, IReadOnlyDictionary<string, string> Properties);

// ---- Repositories ----
public sealed record CreateRepositoryDto
{
    public required string Name { get; init; }

    public required string Path { get; init; }

    public int ChunkSizeKiB { get; init; } = 1024;

    public int CompressionLevel { get; init; } = 3;

    public int MaxConcurrentTasks { get; init; } = 4;

    /// <summary>Size of the pack files new chunks are stored in, 16–512 MiB.</summary>
    public int PackSizeMiB { get; init; } = 64;

    /// <summary>The backup proxy that holds it (its directory is a path on that machine); null: on this server.</summary>
    public Guid? HostProxyId { get; init; }

    /// <summary>A repository on S3-compatible object storage instead of a directory (<see cref="Path"/> is then ignored).</summary>
    public ObjectStoreRequestDto? ObjectStore { get; init; }

    /// <summary>
    /// Encrypts the new repository with this key of the key list (spec 2026-12-09-2316); null: not encrypted. A
    /// repository found at the place is added as it is, with the key its repo.json names.
    /// </summary>
    public Guid? EncryptionKeyId { get; init; }
}

/// <summary>
/// A repository on S3-compatible object storage (spec 2026-11-27-0924): where it is, how its certificate is trusted, its
/// keys, and its limits. On an update, a null or empty secret keeps the stored one.
/// </summary>
public sealed record ObjectStoreRequestDto
{
    /// <summary>https endpoint, e.g. https://s3.eu-central-1.amazonaws.com or https://nas.example:9000.</summary>
    public required string Endpoint { get; init; }

    public string Region { get; init; } = "us-east-1";

    public required string Bucket { get; init; }

    /// <summary>The repository's folder in the bucket; empty for the whole bucket.</summary>
    public string Prefix { get; init; } = string.Empty;

    /// <summary>Bucket in the path (most S3-compatible services) rather than in the host name (AWS virtual-hosted style).</summary>
    public bool PathStyle { get; init; } = true;

    /// <summary>Only the checksums S3 requires (services that refuse the AWS SDK's newer default checksums).</summary>
    public bool ChecksumsWhenRequired { get; init; } = true;

    /// <summary>"SystemCa" (the system's certificate authorities) or "Pinned" (exactly <see cref="PinnedSpkiSha256"/>).</summary>
    public string TrustMode { get; init; } = "SystemCa";

    public IReadOnlyList<string> PinnedSpkiSha256 { get; init; } = [];

    public required string AccessKey { get; init; }

    public string? SecretKey { get; init; }

    /// <summary>Space it may use, in GiB; null: no limit.</summary>
    public long? QuotaGiB { get; init; }

    /// <summary>Packs younger than this many days are not repacked (providers that bill a minimum storage time, e.g. 90).</summary>
    public int MinRepackAgeDays { get; init; }

    /// <summary>Garbage collection repacks a pack from this share of unused bytes on (20–100).</summary>
    public int RepackUnusedPercent { get; init; } = 50;

    /// <summary>Takes the repository over from another installation whose lease is still fresh.</summary>
    public bool TakeOver { get; init; }

    /// <summary>
    /// S3 Object Lock for a new repository (spec 2026-12-09-2316): "Compliance" (nobody can delete a restore point before
    /// its time, not even the provider's administrators) or "Governance" (only with a special permission); null: none.
    /// The bucket must have Object Lock. A repository found there keeps its own; it cannot be changed later.
    /// </summary>
    public string? ObjectLockMode { get; init; }

    /// <summary>With <see cref="ObjectLockMode"/>: how many days a restore point cannot be deleted after it is made (1–3650).</summary>
    public int ImmutableDays { get; init; } = 30;

    /// <summary>Compliance cannot be shortened or removed by anybody: the form asks for this confirmation.</summary>
    public bool ConfirmCompliance { get; init; }
}

/// <summary>
/// What a look at a bucket's prefix found. <paramref name="State"/>: "Empty" (a repository can be created), "Repository"
/// (one is there: it is added and imported), "NotEmpty" (other objects), "Attacked" (a repository whose repo.json was
/// deleted or overwritten while its earlier version is kept: roll it back), "Untrusted" (pin the certificate's key),
/// "Unreachable" or "Denied" (see the message).
/// </summary>
/// <param name="HeldBy">The installation that holds the repository there now (its lease is fresh), if another.</param>
/// <summary>A rollback of a repository with S3 Object Lock to how its bucket was at <paramref name="To"/>; a preview changes nothing.</summary>
public sealed record ObjectStoreRollbackRequestDto(DateTimeOffset To, bool Preview);

/// <summary>What a rollback did, or (a preview) would do: objects back as they were, newer versions deleted, newer locked objects hidden.</summary>
public sealed record ObjectStoreRollbackDto(
    DateTimeOffset To, bool Preview, int Objects, int Restored, int CopiedBack, int Hidden, int VersionsRemoved, int RestorePoints, IReadOnlyList<string> Locked, string Summary);

public sealed record ObjectStoreProbeDto(string State, string Message, CertificateDto? Certificate, Guid? RepositoryId = null, int? ChunkSizeKiB = null, string? HeldBy = null)
{
    /// <summary>For "Repository": the fingerprint of the key it is encrypted with; null: not encrypted.</summary>
    public string? EncryptionFingerprint { get; init; }

    /// <summary>Whether the bucket has S3 Object Lock; null: not known (the service did not say).</summary>
    public bool? ObjectLockEnabled { get; init; }

    /// <summary>Whether the bucket keeps versions.</summary>
    public bool? VersioningEnabled { get; init; }

    /// <summary>The bucket's default retention ("governance, 30 day(s)"), which a repository with Object Lock refuses; null: none.</summary>
    public string? DefaultRetention { get; init; }

    /// <summary>How far this server's clock is off the service's, in seconds (more than 300 is refused for Object Lock).</summary>
    public int? ClockSkewSeconds { get; init; }

    /// <summary>Whether a new repository there can have Object Lock, and if not, why not (null: it can).</summary>
    public string? ObjectLockProblem { get; init; }

    /// <summary>For "Repository": its Object Lock ("30 day(s), compliance"); null: none.</summary>
    public string? RepositoryObjectLock { get; init; }
}

/// <summary>A repository on object storage as the list shows it (no secret).</summary>
public sealed record ObjectStoreInfoDto(
    string Endpoint, string Region, string Bucket, string Prefix, bool PathStyle, bool ChecksumsWhenRequired, string TrustMode, IReadOnlyList<string> PinnedSpkiSha256,
    string AccessKey, long? QuotaGiB, int MinRepackAgeDays, int RepackUnusedPercent)
{
    /// <summary>"compliance" or "governance" when restore points are kept with S3 Object Lock; null: none.</summary>
    public string? ObjectLockMode { get; init; }

    /// <summary>With <see cref="ObjectLockMode"/>: how many days a restore point cannot be deleted.</summary>
    public int ImmutableDays { get; init; }
}

/// <summary>Converts a repository with one file per chunk to pack files of <see cref="PackSizeMiB"/>.</summary>
public sealed record ConvertRepositoryDto
{
    public int PackSizeMiB { get; init; } = 64;
}

public sealed record RepositoryDto(
    Guid Id,
    string Name,
    string Kind,
    string Path,
    Guid RepositoryUuid,
    int ChunkSize,
    int CompressionLevel,
    int MaxConcurrentTasks,
    string State,
    long? TotalBytes,
    long? FreeBytes,
    int RestorePoints,
    long LogicalBytes,
    string? LastError,
    int Format = 0,
    long PackSize = 0,
    bool PackingUnfinished = false,
    Guid? ScaleOutId = null,
    string? ExtentState = null,
    bool Maintenance = false,
    DateTimeOffset? MaintenanceSinceUtc = null,
    int Chains = 0,
    int Extents = 0,
    ScaleOutSettingsDto? Settings = null,
    Guid? HostProxyId = null,
    ObjectStoreInfoDto? ObjectStore = null)
{
    /// <summary>Encrypted with this key of the key list (spec 2026-12-09-2316); null: not encrypted.</summary>
    public Guid? EncryptionKeyId { get; init; }

    /// <summary>The fingerprint of the key it is encrypted with (also when that key is not in the list); null: not encrypted.</summary>
    public string? EncryptionFingerprint { get; init; }
}

// ---- Jobs ----
public sealed record ScheduleDto(string Kind, string TimeOfDay, IReadOnlyList<DayOfWeek> Days, string TimeZoneId);

/// <summary>A VM of a job. <see cref="WithMemory"/>: back it up with a snapshot with memory (it can be resumed on restore).</summary>
/// <param name="Settings">
/// The VM's own settings, only those that differ from the job (never the values that result). Saving a job without
/// them keeps the VM's settings as they are; an empty object clears them.
/// </param>
public sealed record JobObjectDto(string NativeId, string Name, bool WithMemory = false, JobObjectSettingsDto? Settings = null);

public sealed record JobDto(
    Guid Id,
    string Name,
    string? Description,
    bool Enabled,
    Guid ConnectionId,
    string ConnectionName,
    Guid RepositoryId,
    string RepositoryName,
    int RetentionPoints,
    ScheduleDto Schedule,
    IReadOnlyList<JobObjectDto> Objects,
    DateTimeOffset? NextRunUtc,
    DateTimeOffset? LastRunUtc,
    string? LastResult,
    bool IsRunning,
    int MaxParallelVms,
    int NbdConnectionsPerDisk,
    int RetryCount,
    string TransportMode,
    int MaxParallelDisks,
    bool GuestProcessing,
    string GuestFailurePolicy,
    Guid? GuestCredentialId,
    string GuestProcessingMode = GuestProcessingModes.Vss,
    Guid? SqlCredentialId = null,
    bool SqlSnapshotCopyOnly = false,
    SqlBackupSettingsDto? SqlBackup = null,
    bool KubernetesPodVolumes = false,
    DateTimeOffset? SqlNextRunUtc = null,
    bool FromStorageSnapshots = false,
    int? MaxVmsPerArraySnapshot = null,
    bool FailoverToStandardBackup = true,
    ComputerBackupSettingsDto? Computer = null,
    int HiddenObjects = 0,
    IReadOnlyList<Guid>? ProxyIds = null,
    int RetentionWeekly = 0,
    int RetentionMonthly = 0,
    int RetentionYearly = 0,
    Guid? LastSessionId = null);

/// <summary>
/// SQL Server backups the agent runs in the job's VMs (the log chain): transaction log backups every
/// <see cref="LogIntervalMinutes"/>, native full backups (the chain base without the SQL Server snapshot, or for all
/// databases) and full backups of the system databases on their own schedules.
/// </summary>
public sealed record SqlBackupSettingsDto(
    bool Enabled = false,
    int LogIntervalMinutes = 60,
    ScheduleDto? FullSchedule = null,
    ScheduleDto? SystemSchedule = null,
    bool FullForAllDatabases = false,
    bool FullOnChainBreak = true,
    IReadOnlyList<string>? ExcludedDatabases = null,
    string? StagingFolder = null)
{
    /// <summary>The intervals offered as presets; longer ones (60 to 1440 minutes) can be chosen freely.</summary>
    public static readonly IReadOnlyList<int> PresetIntervals = [5, 15, 30, 60];

    public static bool IsValidInterval(int minutes) => minutes is 5 or 15 or 30 || minutes is >= 60 and <= 1440;
}

public sealed record SaveJobDto
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public bool Enabled { get; init; } = true;

    public required Guid ConnectionId { get; init; }

    public required Guid RepositoryId { get; init; }

    public int RetentionPoints { get; init; } = 14;

    /// <summary>Besides the newest points: the newest restore point of each of this many recent weeks (GFS; 0: none).</summary>
    public int RetentionWeekly { get; init; }

    /// <summary>The newest restore point of each of this many recent months (0: none).</summary>
    public int RetentionMonthly { get; init; }

    /// <summary>The newest restore point of each of this many recent years (0: none).</summary>
    public int RetentionYearly { get; init; }

    public required ScheduleDto Schedule { get; init; }

    public required List<JobObjectDto> Objects { get; init; }

    public int MaxParallelVms { get; init; } = 2;

    public int NbdConnectionsPerDisk { get; init; } = 4;

    /// <summary>Disks of one VM read at the same time (each is its own stream).</summary>
    public int MaxParallelDisks { get; init; } = 2;

    /// <summary>Application-consistent backups through the guest agent (VSS).</summary>
    public bool GuestProcessing { get; init; }

    /// <summary><see cref="GuestFailurePolicies"/>: crash-consistent with a warning (default) or fail the VM.</summary>
    public string GuestFailurePolicy { get; init; } = GuestFailurePolicies.CrashConsistentWithWarning;

    /// <summary>Windows credentials to install the agent where it is missing (optional).</summary>
    public Guid? GuestCredentialId { get; init; }

    /// <summary><see cref="GuestProcessingModes"/>: VSS (default) or the SQL Server snapshot.</summary>
    public string GuestProcessingMode { get; init; } = GuestProcessingModes.Vss;

    /// <summary>SQL Server snapshot: the Windows account or SQL Server login the agent uses (sysadmin).</summary>
    public Guid? SqlCredentialId { get; init; }

    /// <summary>SQL Server snapshot: copy-only backups instead of regular full backups (default: regular full backups).</summary>
    public bool SqlSnapshotCopyOnly { get; init; }

    /// <summary>SQL Server backups in the VMs (log chain); null: off.</summary>
    public SqlBackupSettingsDto? SqlBackup { get; init; }

    /// <summary>
    /// Kubernetes: back up every pod volume that is not a PVC (emptyDir and the like), not only those a pod names in
    /// <c>backup.velero.io/backup-volumes</c>; needs the node agent.
    /// </summary>
    public bool KubernetesPodVolumes { get; init; }

    /// <summary>Backup from storage snapshots where the disks lie on turned-on volumes of a storage system (off: the normal path).</summary>
    public bool FromStorageSnapshots { get; init; }

    /// <summary>The most VMs per array snapshot (1–1000); null: all VMs of the job on a volume share one.</summary>
    public int? MaxVmsPerArraySnapshot { get; init; }

    /// <summary>When the array path fails for a VM, read it from its VM snapshot (default); false: the VM fails.</summary>
    public bool FailoverToStandardBackup { get; init; } = true;

    /// <summary>A job of the computers' connection: how its computers are backed up (null: the defaults).</summary>
    public ComputerBackupSettingsDto? Computer { get; init; }

    public int RetryCount { get; init; } = 2;

    /// <summary>"Automatic" (NBD, otherwise HTTP export), "NbdOnly" or "HttpExportOnly".</summary>
    public string TransportMode { get; init; } = TransportModes.Automatic;

    /// <summary>vSphere: the backup proxies that may read the disks (HotAdd); empty: automatic.</summary>
    public IReadOnlyList<Guid> ProxyIds { get; init; } = [];
}

public static class TransportModes
{
    public const string Automatic = "Automatic";
    public const string NbdOnly = "NbdOnly";
    public const string HttpExportOnly = "HttpExportOnly";
}

/// <param name="Objects">Back up only these objects of the job (native ids), e.g. to retry the VMs that failed; null: all.</param>
public sealed record RunJobDto(bool ActiveFull = false, IReadOnlyList<string>? Objects = null);

// ---- Sessions ----
/// <param name="Runs">For a run of a backup or copy job (or a day of its SQL Server backups): its place among the job's runs.</param>
public sealed record SessionDetailDto(SessionSummaryDto Session, IReadOnlyList<SessionTaskDto> Tasks, SessionJobRunsDto? Runs = null);

/// <summary>A session's place among the runs of its job, to step to the run before and after it.</summary>
/// <param name="JobId">The backup or copy job; null when it was removed.</param>
/// <param name="CopyJob">The job is a copy job.</param>
/// <param name="Number">The how-manieth run of the job this is (1 is the oldest kept).</param>
/// <param name="Count">How many runs of the job the server keeps.</param>
public sealed record SessionJobRunsDto(Guid? JobId, bool CopyJob, int Number, int Count, Guid? OlderId, DateTimeOffset? OlderUtc, Guid? NewerId, DateTimeOffset? NewerUtc);

/// <summary>
/// A session's throughput over its run time: one point per <see cref="BucketSeconds"/> (at most about 150 points), each with
/// the rates since the point before. Empty until the session moved data for a while.
/// </summary>
public sealed record SessionThroughputDto(DateTimeOffset StartedUtc, double Seconds, int BucketSeconds, IReadOnlyList<ThroughputPointDto> Points);

/// <summary>Rates in bytes per second up to <see cref="Second"/> (seconds since the session started).</summary>
public sealed record ThroughputPointDto(int Second, double Processed, double Read, double Stored);

public sealed record StartedDto(Guid SessionId);

// ---- Restore points ----
/// <param name="Kind">"disk", or "files" for a volume backed up file by file (with <paramref name="FileCount"/> and <paramref name="IssueCount"/>).</param>
public sealed record RestorePointDiskDto(
    string Key, string Name, long CapacityBytes, string? StorageId, string? StorageName, string Mode, string? FullReason, long ReadBytes, long NewStoredBytes,
    string Kind = "disk", long? FileCount = null, long? IssueCount = null);

public sealed record RestorePointNicDto(string Device, string Mac, string NetworkId, string NetworkName);

/// <param name="SqlUserDatabaseCount">The user databases of <c>SqlDatabaseCount</c> (not master, model, msdb); null if not known yet.</param>
/// <param name="SqlConsistentCount">Of <c>SqlUserDatabaseCount</c>, the application-consistent databases.</param>
/// <param name="ConsistencyWarning">The consistency is worse than the job promised; not for a SQL Server snapshot's own note.</param>
/// <param name="DomainControllerEvidence">
/// Only from <c>GET /api/restore-points/{id}</c>, for a restore point with memory, which has no guest details: why the VM is
/// known to be a domain controller anyway (its agent, or another restore point of it); null if nothing shows it.
/// </param>
/// <param name="LeftOutDisks">
/// Only from <c>GET /api/restore-points/{id}</c>: the VM's disks the restore point does not contain; null when not known
/// (the restore point could not be read).
/// </param>
/// <param name="FirmwareState">
/// Only from <c>GET /api/restore-points/{id}</c>, for a VM or computer: whether the restore point holds the VM's UEFI
/// variables (and vTPM), in short; null for other restore points.
/// </param>
public sealed record RestorePointDto(
    Guid Id,
    Guid RepositoryId,
    Guid? JobId,
    string JobName,
    Guid? ConnectionId,
    string VmNativeId,
    string VmName,
    DateTimeOffset CreatedUtc,
    string Kind,
    string State,
    long LogicalBytes,
    long NewStoredBytes,
    IReadOnlyList<RestorePointDiskDto> Disks,
    IReadOnlyList<RestorePointNicDto> Nics,
    int VCpus,
    long MemoryBytes,
    string? Firmware,
    string Consistency = "crash",
    string? ConsistencyReason = null,
    int? SqlDatabaseCount = null,
    bool DomainController = false,
    string? AdDomain = null,
    bool HasVmGenerationId = true,
    long? MemoryImageBytes = null,
    string? DomainControllerEvidence = null,
    int? SqlConsistentCount = null,
    bool ConsistencyWarning = false,
    int? SqlUserDatabaseCount = null,
    string ObjectKind = RestorePointObjectKinds.Vm,
    Guid? SessionId = null,
    IReadOnlyList<string>? OnTape = null,
    Guid? CopyJobId = null,
    Guid? CopiedFromId = null,
    IReadOnlyList<RestorePointLeftOutDiskDto>? LeftOutDisks = null,
    RestorePointFirmwareStateDto? FirmwareState = null)
{
    /// <summary>In a repository with S3 Object Lock: it cannot be deleted before this; null otherwise.</summary>
    public DateTimeOffset? ImmutableUntilUtc { get; init; }
}

/// <summary>
/// The firmware state a VM's restore point holds: its UEFI variables (Secure Boot keys, boot entries) and, with them, its
/// vTPM, which a restore writes back before the first start. Never the data itself.
/// </summary>
/// <param name="Saved">
/// The restore point holds the UEFI variables; false for older restore points, BIOS VMs, computers, and when the backup
/// could not read them.
/// </param>
/// <param name="Kind">What was saved: "vmware-nvram", "xen-nvram" or "hyperv-vmgs"; null when nothing was.</param>
/// <param name="SizeBytes">The size of what was saved; 0 when nothing was.</param>
/// <param name="Encrypted">The platform encrypted what was saved (an encrypted VM home); a restore needs the original key.</param>
/// <param name="HasVtpm">The VM had a virtual TPM.</param>
/// <param name="KeyProvider">The key provider of the VM's encryption; null without encryption.</param>
public sealed record RestorePointFirmwareStateDto(bool Saved, string? Kind, long SizeBytes, bool Encrypted, bool HasVtpm, string? KeyProvider);

/// <summary>A disk of the VM that its restore point does not contain; a restore creates it empty or leaves it out.</summary>
/// <param name="Bootable">The VM boots from it: without it, the restored VM does not start.</param>
/// <param name="Reason">Job (left out by the job), Marker ([NOBAK] in its name) or Unsupported (the platform cannot back it up); null in older restore points.</param>
public sealed record RestorePointLeftOutDiskDto(string Key, string Name, long CapacityBytes, bool Bootable, string? Reason);

/// <summary>What a restore point holds: a VM, or a Kubernetes namespace (its objects and volumes).</summary>
public static class RestorePointObjectKinds
{
    public const string Vm = "Vm";
    public const string KubernetesNamespace = "KubernetesNamespace";

    /// <summary>The cluster-scoped objects of a whole-cluster job's run (CRDs, ClusterRoles and their bindings, classes).</summary>
    public const string KubernetesCluster = "KubernetesCluster";

    /// <summary>A computer backed up by its agent (its disks as images).</summary>
    public const string Computer = "Computer";
}

public sealed record VerifyResultDto(bool Ok, long CheckedChunks, IReadOnlyList<string> Problems);

// ---- Backups overview (one row per VM, GET /api/restore-points/vms) ----

/// <summary>The state of a VM in a job (<see cref="BackupVmJobDto.State"/>) and of the whole VM (<see cref="BackupVmDto.State"/>).</summary>
public static class BackupVmStates
{
    /// <summary>A restore point of the job's most recent scheduled run is there.</summary>
    public const string Ok = "ok";

    /// <summary>The VM missed the most recent scheduled run that started at least 12 hours ago.</summary>
    public const string Stale = "stale";

    /// <summary>The VM is in the job but has no restore point of it.</summary>
    public const string NoPoint = "nopoint";

    /// <summary>The job has no schedule: it never marks a VM as stale.</summary>
    public const string Manual = "manual";

    /// <summary>The job is disabled.</summary>
    public const string Disabled = "disabled";

    /// <summary>Restore points without a job, or of a deleted job.</summary>
    public const string NoJob = "nojob";
}

/// <summary>The newest restore point of a VM (in a job, or overall), without disks and NICs.</summary>
public sealed record BackupVmPointDto(
    Guid Id,
    Guid? JobId,
    DateTimeOffset CreatedUtc,
    string Kind,
    string Consistency,
    string? ConsistencyReason,
    long LogicalBytes,
    int SqlDatabaseCount,
    bool DomainController,
    string? AdDomain,
    long? MemoryImageBytes = null,
    int? SqlConsistentCount = null,
    bool ConsistencyWarning = false,
    int? SqlUserDatabaseCount = null,
    string ObjectKind = RestorePointObjectKinds.Vm,
    bool HasDisks = true);

/// <summary>
/// A VM in one job: its restore points there and its state. <see cref="JobId"/> is null (and <see cref="JobExists"/>
/// false) for restore points without a job: their job was deleted, and <see cref="JobName"/> is the name stored with the
/// newest of them.
/// </summary>
public sealed record BackupVmJobDto(
    Guid? JobId,
    string JobName,
    bool JobExists,
    bool Enabled,
    ScheduleDto? Schedule,
    int PointCount,
    long StoredBytes,
    IReadOnlyList<Guid> RepositoryIds,
    BackupVmPointDto? Latest,
    string State,
    DateTimeOffset? MissedRunUtc,
    Guid? CopyJobId = null);

/// <summary>One VM with its jobs; <see cref="State"/> is <c>stale</c> if one of its jobs is, else <c>nopoint</c> without any restore point, else <c>ok</c>.</summary>
/// <param name="PlatformId">A namespace's cluster (its platform id; namespaces are unique only within it); null for a VM.</param>
public sealed record BackupVmDto(
    string VmNativeId,
    string VmName,
    Guid? ConnectionId,
    IReadOnlyList<BackupVmJobDto> Jobs,
    int PointCount,
    long StoredBytes,
    BackupVmPointDto? Latest,
    string State,
    string? PlatformId = null);

// ---- Dashboard ----
public sealed record DashboardDto(
    int JobsSucceeded24h,
    int JobsWarning24h,
    int JobsFailed24h,
    int ProtectedVms,
    int UnprotectedVms,
    IReadOnlyList<SessionSummaryDto> RunningSessions,
    IReadOnlyList<SessionSummaryDto> RecentSessions,
    IReadOnlyList<RepositoryDto> Repositories);

/// <summary>A backdafuckup agent in a Windows guest.</summary>
public sealed record AgentDto
{
    public Guid Id { get; init; }

    public required string HostName { get; init; }

    public string? DnsName { get; init; }

    public string? VmNativeId { get; init; }

    public string? VmName { get; init; }

    public string? OsName { get; init; }

    public string? OsVersion { get; init; }

    /// <summary>"net10" or "net48".</summary>
    public required string Build { get; init; }

    public required string Version { get; init; }

    public string? VssProvider { get; init; }

    public string? IpAddresses { get; init; }

    public string? RemoteAddress { get; init; }

    public bool Online { get; init; }

    /// <summary>False while the agent still runs files older than the server's build (it updates itself).</summary>
    public bool UpToDate { get; init; }

    /// <summary>The agent can restore files into its guest (reported with its last poll).</summary>
    public bool CanRestoreFiles { get; init; }

    /// <summary>The agent runs SQL Server jobs (inventory, restore, publish).</summary>
    public bool CanRunSql { get; init; }

    /// <summary>The agent can publish a SQL Server database from a restore point into its guest.</summary>
    public bool CanPublishSql { get; init; }

    /// <summary>The agent can restore a SQL Server database from a restore point into its guest (write the files and attach them).</summary>
    public bool CanRestoreSql { get; init; }

    public DateTimeOffset EnrolledUtc { get; init; }

    public DateTimeOffset LastContactUtc { get; init; }

    /// <summary>The agent runs on a domain controller (domain role 4 or 5).</summary>
    public bool DomainController { get; init; }

    /// <summary>The computer's DNS domain.</summary>
    public string? Domain { get; init; }
}

public sealed record AgentBuildDto(string Name, string Version, long SizeBytes, string FilesHash);

public sealed record AgentSettingsDto
{
    /// <summary>The address under which the guests reach the backup server.</summary>
    public string? ServerUrl { get; init; }

    /// <summary>Lets new agents enroll; part of the setup package and the push installation.</summary>
    public required string EnrollmentSecret { get; init; }

    /// <summary>SPKI SHA-256 of the server certificate the agents pin (empty: Windows certificate validation).</summary>
    public IReadOnlyList<string> ServerPins { get; init; } = [];

    public IReadOnlyList<AgentBuildDto> Builds { get; init; } = [];

    public required string PackageDirectory { get; init; }
}

public sealed record AgentSettingsUpdateDto(string? ServerUrl);

/// <summary>Push installation of the guest agent into VMs of a pool, with Windows administrator credentials.</summary>
/// <param name="Hosts">Computers by host name or address (physical machines, no VM of a connection); then ConnectionId and Vms may be empty.</param>
/// <param name="HyperVHosts">Hyper-V hosts or cluster names that get the proxy agent as their host agent (a cluster's other nodes follow).</param>
public sealed record InstallAgentsDto(Guid ConnectionId, IReadOnlyList<JobObjectDto> Vms, Guid CredentialId, IReadOnlyList<string>? Hosts = null, IReadOnlyList<string>? HyperVHosts = null);

/// <summary>Windows administrator credentials (for the push installation of the agent); the password is never returned.</summary>
public sealed record WindowsCredentialDto(Guid Id, string UserName, string? Description, DateTimeOffset CreatedUtc);

public sealed record SaveWindowsCredentialDto(string UserName, string Password, string? Description);

/// <summary>A Linux account for file restores over SSH (secrets are never returned).</summary>
public sealed record LinuxCredentialDto(Guid Id, string UserName, string? Description, bool UsesPrivateKey, bool HasSudoPassword, DateTimeOffset CreatedUtc);

/// <param name="PrivateKey">OpenSSH or PEM private key; password or key is required.</param>
/// <param name="SudoPassword">For accounts other than root whose sudo asks for a password.</param>
public sealed record SaveLinuxCredentialDto(string UserName, string? Password, string? PrivateKey, string? Passphrase, string? SudoPassword, string? Description);

/// <summary>An SSH host key trusted on first use.</summary>
public sealed record SshHostKeyDto(Guid Id, string Host, int Port, string KeyType, string Fingerprint, DateTimeOffset TrustedUtc, string? TrustedBy);

public static class GuestProcessingModes
{
    /// <summary>VSS: every VSS-aware application; the VM snapshot must finish within 10 s.</summary>
    public const string Vss = "Vss";

    /// <summary>
    /// SQL Server 2022+: the databases' writes are suspended for the snapshot, without a time limit. VMs where no database
    /// can be suspended (no SQL Server, an older one, no rights) use VSS.
    /// </summary>
    public const string SqlSnapshot = "SqlSnapshot";
}

public static class GuestFailurePolicies
{
    public const string CrashConsistentWithWarning = "CrashConsistentWithWarning";
    public const string FailVm = "FailVm";
}

/// <summary>Result of "Test VSS": prepare, freeze and thaw in the guest without a VM snapshot.</summary>
public sealed record AgentTestResultDto(bool Ok, string Message, IReadOnlyList<string> Log);

/// <summary>How the mover pods get their pull secret in the cluster's work namespace.</summary>
public static class MoverPullSecretModes
{
    /// <summary>The server creates <c>backdafuckup-registry</c> from the pull credentials (or the push credentials).</summary>
    public const string Create = "Create";

    /// <summary>A secret the cluster already has, named in <see cref="MoverImageDto.ExistingSecret"/>.</summary>
    public const string Existing = "Existing";

    /// <summary>No pull secret: the registry allows anonymous pulls, or the nodes have credentials.</summary>
    public const string None = "None";
}

/// <summary>
/// The mover image: the registry the server pushes it to (secrets are never returned), the image the server ships and
/// the one last pushed. Pods reference the pushed image by digest.
/// </summary>
public sealed record MoverImageDto
{
    /// <summary>Host name and port of the registry's API, e.g. <c>registry.corp.example:8443</c>; empty until set.</summary>
    public string Registry { get; init; } = string.Empty;

    public string Repository { get; init; } = "backdafuckup/mover";

    public string? UserName { get; init; }

    public bool HasPassword { get; init; }

    public string PullSecret { get; init; } = MoverPullSecretModes.Create;

    /// <summary>A read-only user for the pull secret; empty: the push user.</summary>
    public string? PullUserName { get; init; }

    public bool HasPullPassword { get; init; }

    public string? ExistingSecret { get; init; }

    /// <summary>The User-Agent the server sends to the registry; null: <see cref="DefaultUserAgent"/>.</summary>
    public string? UserAgent { get; init; }

    /// <summary>
    /// Starts like the Docker client's (<c>docker/…</c>), because proxies in front of registries often pass Docker clients only.
    /// </summary>
    public string DefaultUserAgent { get; init; } = string.Empty;

    /// <summary>The image this server version ships; null when it has none (see <see cref="ShippedProblem"/>).</summary>
    public MoverImageBuildDto? Shipped { get; init; }

    public string? ShippedProblem { get; init; }

    public MoverImagePushDto? Pushed { get; init; }

    /// <summary>The pushed image is the shipped one, in the registry and repository set now.</summary>
    public bool UpToDate { get; init; }
}

public sealed record MoverImageBuildDto(string Version, string Digest, string Tag, long SizeBytes);

public sealed record MoverImagePushDto(string Reference, string Tag, string Digest, string Version, DateTimeOffset PushedUtc);

/// <summary>Saves the registry settings; a null password keeps the stored one, an empty one removes it. An empty User-Agent uses the default.</summary>
public sealed record SaveMoverImageDto(
    string Registry,
    string Repository,
    string? UserName,
    string? Password,
    string PullSecret,
    string? PullUserName,
    string? PullPassword,
    string? ExistingSecret,
    string? UserAgent = null);

/// <summary>The result of a push: the image as it is now, and a line per step.</summary>
public sealed record MoverPushResultDto(MoverImageDto Image, IReadOnlyList<string> Log);
