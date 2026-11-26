namespace Backdafuckup.Server.Data;

/// <summary>When a copy job runs: as soon as its backup jobs have new restore points, or on its schedule.</summary>
public enum CopyJobMode
{
    Immediate,
    Scheduled,
}

/// <summary>
/// A backup copy job: copies the restore points (and SQL Server backups) of backup jobs into another repository, where
/// the copies have a retention of their own. The copies belong to no backup job; they carry the copy job's id.
/// </summary>
public sealed class CopyJobEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public required string Name { get; set; }

    public string? Description { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Backup jobs whose restore points it copies.</summary>
    public List<Guid> SourceJobIds { get; set; } = [];

    /// <summary>The repository the copies go to (a directory, one on a proxy, or a scale-out repository).</summary>
    public Guid TargetRepositoryId { get; set; }

    public CopyJobMode Mode { get; set; }

    public bool IncludeSqlBackups { get; set; } = true;

    /// <summary>For <see cref="CopyJobMode.Scheduled"/>; its time zone is also the one retention counts weeks, months and years in.</summary>
    public JobSchedule Schedule { get; set; } = new();

    /// <summary>When copying may run (e.g. at night over a WAN link); null: any time. A copy running at its end pauses and continues at the next start.</summary>
    public ScaleOutWindow? Window { get; set; }

    /// <summary>Upper limit of the stored bytes sent per second (MB/s); null: none.</summary>
    public int? MaxMBps { get; set; }

    public int RetentionPoints { get; set; } = 14;

    public int RetentionWeekly { get; set; }

    public int RetentionMonthly { get; set; }

    public int RetentionYearly { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset? LastRunUtc { get; set; }

    public SessionResult? LastResult { get; set; }

    /// <summary>When the schedule runs it next (set by the scheduler).</summary>
    public DateTimeOffset? NextRunUtc { get; set; }

    /// <summary>A source job finished a run since the copy job last started (immediate mode): it runs when it may.</summary>
    public DateTimeOffset? TriggeredUtc { get; set; }

    /// <summary>The last run paused at its window's end, or could not start outside it: it continues at the next start.</summary>
    public bool ResumePending { get; set; }

    public uint Version { get; set; }

    public Engine.RetentionPolicy Retention() => new(RetentionPoints, RetentionWeekly, RetentionMonthly, RetentionYearly);
}

public enum CopyItemKind
{
    RestorePoint,
    SqlBackup,
}

public enum CopyItemState
{
    /// <summary>Being copied (or the server stopped while it was).</summary>
    Copying,

    Copied,

    /// <summary>Stopped part way (window end, stop, restart): the next run continues, reusing what arrived.</summary>
    Interrupted,

    /// <summary>Not copied and never will be (retention would not keep it, its source is gone, or it failed too often).</summary>
    Skipped,

    /// <summary>The last attempt failed; tried again with the next run.</summary>
    Failed,
}

/// <summary>What a copy job did with one source object (a restore point or SQL Server backup).</summary>
public sealed class CopyJobItemEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid CopyJobId { get; set; }

    public CopyItemKind Kind { get; set; }

    /// <summary>The restore point or SQL Server backup copied.</summary>
    public Guid SourceId { get; set; }

    /// <summary>The copy's id (kept across attempts, so a copy committed before a crash is found again).</summary>
    public Guid? TargetId { get; set; }

    /// <summary>The repository (extent) the copy goes to.</summary>
    public Guid? TargetRepositoryId { get; set; }

    public CopyItemState State { get; set; }

    public int Attempts { get; set; }

    public string? Error { get; set; }

    /// <summary>Stored bytes sent (the chunks the target lacked).</summary>
    public long Bytes { get; set; }

    public Guid? SessionId { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }
}
