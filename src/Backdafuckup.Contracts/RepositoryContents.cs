namespace Backdafuckup.Contracts;

/// <summary>
/// What a repository holds (spec 2026-12-15-1848): totals, its last maintenance, and its backups per backup job, copy job
/// and "Without job". Only available restore points count; a scale-out repository counts all its extents.
/// </summary>
/// <param name="StoredBytes">≈ what the restore points and SQL Server backups added to the repository (deduplicated, compressed).</param>
/// <param name="LogicalBytes">The size of the disks the restore points hold.</param>
/// <param name="Deleting">Restore points being deleted.</param>
public sealed record RepositoryContentsDto(
    Guid RepositoryId,
    string Name,
    int RestorePoints,
    int Objects,
    int SqlBackups,
    long StoredBytes,
    long LogicalBytes,
    int Deleting,
    RepositoryMaintenanceDto? LastMaintenance,
    IReadOnlyList<RepositoryContentGroupDto> Groups);

/// <summary>The newest maintenance session of a repository (or of one of its extents).</summary>
public sealed record RepositoryMaintenanceDto(Guid SessionId, string Name, string State, DateTimeOffset CreatedUtc, DateTimeOffset? EndedUtc, string? Summary);

/// <summary>The kinds of <see cref="RepositoryContentGroupDto"/>.</summary>
public static class RepositoryContentGroupKinds
{
    /// <summary>The restore points of an existing backup job.</summary>
    public const string Job = "job";

    /// <summary>The copies of a backup copy job (existing or removed).</summary>
    public const string Copy = "copy";

    /// <summary>Restore points of deleted jobs.</summary>
    public const string None = "none";
}

/// <summary>The backups of one job in a repository (<see cref="RepositoryContentGroupKinds"/>).</summary>
/// <param name="Exists">Whether the job (or copy job) still exists.</param>
public sealed record RepositoryContentGroupDto(
    string Kind,
    Guid? JobId,
    Guid? CopyJobId,
    string Name,
    bool Exists,
    int RestorePoints,
    int SqlBackups,
    long StoredBytes,
    long LogicalBytes,
    DateTimeOffset? OldestUtc,
    DateTimeOffset? NewestUtc,
    IReadOnlyList<RepositoryContentObjectDto> Objects);

/// <summary>One VM, computer or namespace within a group.</summary>
/// <param name="Scope">The platform id of a namespace or computer (their ids are unique only there); null for a VM.</param>
/// <param name="Extents">The extents its data is on (scale-out repositories only).</param>
public sealed record RepositoryContentObjectDto(
    string ObjectNativeId,
    string? Scope,
    string Name,
    string ObjectKind,
    int RestorePoints,
    int SqlBackups,
    long StoredBytes,
    long LogicalBytes,
    DateTimeOffset? OldestUtc,
    DateTimeOffset? NewestUtc,
    IReadOnlyList<string> Extents);

/// <summary>
/// Which backups of a repository to delete: those of a backup job, of a copy job, or those without a job (exactly one),
/// optionally only of one object. <paramref name="ExpectedCount"/>: the count the preview showed (start only).
/// </summary>
public sealed record DeleteBackupsDto(
    Guid? JobId = null,
    Guid? CopyJobId = null,
    bool WithoutJob = false,
    string? ObjectNativeId = null,
    string? Scope = null,
    int? ExpectedCount = null);

/// <summary>What deleting would do: the restore points it deletes, their ≈ stored size, and those it skips and why.</summary>
public sealed record DeleteBackupsPreviewDto(int RestorePoints, long StoredBytes, IReadOnlyList<SkippedRestorePointDto> Skipped);

public sealed record SkippedRestorePointDto(Guid Id, string ObjectName, DateTimeOffset CreatedUtc, string Reason);

/// <summary>The maintenance sessions that delete the restore points (one per repository or extent).</summary>
public sealed record DeleteBackupsStartedDto(IReadOnlyList<Guid> SessionIds, int RestorePoints);
