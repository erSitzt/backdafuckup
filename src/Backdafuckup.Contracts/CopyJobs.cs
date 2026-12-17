namespace Backdafuckup.Contracts;

/// <summary>When copying may run: on these days from <see cref="Start"/> to <see cref="End"/> (local "HH:mm"; an end before the start is the next day).</summary>
public sealed record CopyWindowDto(IReadOnlyList<DayOfWeek> Days, string Start = "22:00", string End = "06:00", string TimeZoneId = "UTC");

/// <param name="Mode"><c>Immediate</c> (after each run of a source job) or <c>Scheduled</c> (on <paramref name="Schedule"/>).</param>
/// <param name="Window">Null: copying may run any time.</param>
/// <param name="MaxMBps">Upper limit of the bytes sent per second; null: none.</param>
public sealed record CopyJobRequestDto(
    string Name,
    IReadOnlyList<Guid> SourceJobIds,
    Guid TargetRepositoryId,
    string Mode = "Immediate",
    bool IncludeSqlBackups = true,
    ScheduleDto? Schedule = null,
    CopyWindowDto? Window = null,
    int? MaxMBps = null,
    int RetentionPoints = 14,
    int RetentionWeekly = 0,
    int RetentionMonthly = 0,
    int RetentionYearly = 0,
    bool Enabled = true,
    string? Description = null);

/// <param name="Pending">Restore points of the source jobs not copied yet.</param>
/// <param name="PendingSinceUtc">How old the oldest of them is (how far the copies lag behind).</param>
/// <param name="LastSessionId">The job's newest run; the job list opens it.</param>
public sealed record CopyJobDto(
    Guid Id,
    string Name,
    string? Description,
    bool Enabled,
    IReadOnlyList<Guid> SourceJobIds,
    IReadOnlyList<string> SourceJobs,
    Guid TargetRepositoryId,
    string TargetRepository,
    string Mode,
    bool IncludeSqlBackups,
    ScheduleDto Schedule,
    CopyWindowDto? Window,
    int? MaxMBps,
    int RetentionPoints,
    int RetentionWeekly,
    int RetentionMonthly,
    int RetentionYearly,
    DateTimeOffset? LastRunUtc,
    string? LastResult,
    DateTimeOffset? NextRunUtc,
    bool IsRunning,
    int Pending,
    DateTimeOffset? PendingSinceUtc,
    int Copies,
    Guid? LastSessionId = null);
