namespace Backdafuckup.Contracts;

/// <summary>The cards of the home screen, by id. The order of <see cref="All"/> is the default order.</summary>
public static class HomeCards
{
    public const string Kpis = "kpis";
    public const string Attention = "attention";
    public const string Running = "running";
    public const string Timeline = "timeline";
    public const string Upcoming = "upcoming";
    public const string Repositories = "repos";
    public const string Infrastructure = "infra";
    public const string Sessions = "sessions";
    public const string Actions = "actions";
    public const string RestorePointAge = "rpo";
    public const string InstantRecoveries = "ir";
    public const string StorageSnapshots = "arrays";
    public const string Tape = "tape";
    public const string Sql = "sql";

    public static readonly IReadOnlyList<string> All =
        [Kpis, Attention, Running, Timeline, Upcoming, Repositories, Infrastructure, Sessions, Actions, RestorePointAge, InstantRecoveries, StorageSnapshots, Tape, Sql];

    /// <summary>The cards shown until a user or an administrator chooses others.</summary>
    public static readonly IReadOnlyList<string> DefaultVisible = [Kpis, Attention, Running, Timeline, Upcoming, Repositories, Infrastructure, Sessions, Actions];

    public static string Title(string id) => id switch
    {
        Kpis => "Key figures",
        Attention => "Needs attention",
        Running => "Running now",
        Timeline => "Today and tonight",
        Upcoming => "Next 24 hours",
        Repositories => "Repositories",
        Infrastructure => "Infrastructure",
        Sessions => "Recent sessions",
        Actions => "Quick actions",
        RestorePointAge => "Restore point age",
        InstantRecoveries => "Instant recoveries",
        StorageSnapshots => "Storage snapshots",
        Tape => "Tape",
        Sql => "SQL Server",
        _ => id,
    };

    public static string Description(string id) => id switch
    {
        Kpis => "Last 24 h, protected VMs, restore points, space, infrastructure",
        Attention => "Failures and warnings, each with what to do",
        Running => "Sessions with progress, instant recoveries",
        Timeline => "Runs and plans around now, on a time line",
        Upcoming => "Scheduled jobs, tape copies, SQL backups, rebalance windows",
        Repositories => "Space, growth per week, days left",
        Infrastructure => "Connections, proxies, storage systems, tape, guest agents",
        Sessions => "Latest results with duration and data",
        Actions => "Restore, instant recovery, run a job",
        RestorePointAge => "VMs by the age of their newest restore point",
        InstantRecoveries => "Copies running from backups",
        StorageSnapshots => "Storage systems and their experimental readers",
        Tape => "Libraries, usable tapes, operator requests, next copy",
        Sql => "Last full backups, log backup chains",
        _ => string.Empty,
    };
}

/// <summary>How the home screen arranges its cards.</summary>
public static class HomeStyles
{
    public const string Overview = "overview";
    public const string Timeline = "timeline";
    public const string Wall = "wall";
    public const string Compact = "compact";

    public static readonly IReadOnlyList<string> All = [Overview, Timeline, Wall, Compact];
}

public static class HomeDensities
{
    public const string Comfortable = "comfortable";
    public const string Compact = "compact";

    public static readonly IReadOnlyList<string> All = [Comfortable, Compact];
}

public sealed record HomeCardDto(string Id, bool Visible);

/// <summary>A home screen layout: its style, density and the cards in their order (hidden ones too).</summary>
public sealed record HomeLayoutDto(string Style, string Density, IReadOnlyList<HomeCardDto> Cards);

/// <param name="IsCustom">The user saved a layout of their own (else the default for everyone, or the built-in one).</param>
/// <param name="CanSaveDefault">The user is an administrator and may save the default for everyone.</param>
public sealed record HomeLayoutStateDto(HomeLayoutDto Layout, bool IsCustom, bool CanSaveDefault);

/// <summary>What the home screen shows; only the sections of the cards asked for are filled.</summary>
public sealed record HomeDto(
    DateTimeOffset NowUtc,
    HomeKpisDto? Kpis = null,
    IReadOnlyList<HomeAttentionDto>? Attention = null,
    HomeRunningDto? Running = null,
    HomeTimelineDto? Timeline = null,
    IReadOnlyList<HomePlannedDto>? Upcoming = null,
    IReadOnlyList<HomeRepositoryDto>? Repositories = null,
    IReadOnlyList<HomeInfraRowDto>? Infrastructure = null,
    IReadOnlyList<SessionSummaryDto>? Sessions = null,
    HomeRestorePointAgeDto? RestorePointAge = null,
    IReadOnlyList<InstantRecoveryDto>? InstantRecoveries = null,
    IReadOnlyList<StorageSystemDto>? StorageSnapshots = null,
    HomeTapeDto? Tape = null,
    IReadOnlyList<HomeSqlServerDto>? Sql = null);

/// <param name="VmsOk">VMs of the backups of the last 24 h by their latest result there.</param>
/// <param name="VmsWithRecentPoint">Protected VMs whose newest restore point is under 24 h old.</param>
/// <param name="FullestDaysLeft">Days until the fullest repository is full at its growth of the last week (null: not growing, or no history yet).</param>
public sealed record HomeKpisDto(
    int VmsOk,
    int VmsWarning,
    int VmsFailed,
    int VmsRunning,
    int ProtectedVms,
    int UnprotectedVms,
    int VmsWithRecentPoint,
    string? OldestPointVm,
    DateTimeOffset? OldestPointUtc,
    long RepositoryTotalBytes,
    long RepositoryFreeBytes,
    string? FullestRepository,
    double? FullestUsedRatio,
    double? FullestDaysLeft,
    int InfrastructureOnline,
    int InfrastructureTotal,
    string? InfrastructureDown);

public static class HomeSeverities
{
    public const string Error = "error";
    public const string Warning = "warning";
    public const string Info = "info";
}

/// <summary>Something to look at, with where to look (<see cref="Link"/>, a console path) and what to do.</summary>
public sealed record HomeAttentionDto(string Severity, string Kind, string Title, string? Detail, string? Link, HomeActionDto? Action = null);

/// <summary>An API call the console makes for an attention item (a POST of <see cref="Body"/> as JSON).</summary>
public sealed record HomeActionDto(string Label, string Path, string? Body = null);

public sealed record HomeRunningDto(IReadOnlyList<HomeRunningSessionDto> Sessions, IReadOnlyList<InstantRecoveryDto> InstantRecoveries);

/// <param name="Current">What the session works on now (the objects of its running tasks).</param>
public sealed record HomeRunningSessionDto(SessionSummaryDto Session, int ObjectsDone, int ObjectsTotal, string? Current);

/// <summary>Runs and plans of each job from <see cref="FromUtc"/> to <see cref="ToUtc"/>; the console places them by local time.</summary>
public sealed record HomeTimelineDto(DateTimeOffset FromUtc, DateTimeOffset ToUtc, IReadOnlyList<HomeLaneDto> Lanes);

/// <param name="Kind">backup, tape, sql or maintenance.</param>
/// <param name="PreviousRun">The job's last finished run before the window, drawn as a shadow under its next plan.</param>
/// <param name="RepeatMinutes">The lane repeats every so many minutes (SQL log backups).</param>
public sealed record HomeLaneDto(string Key, string Name, string Kind, Guid? JobId, IReadOnlyList<HomeSpanDto> Spans, HomeSpanDto? PreviousRun = null, int? RepeatMinutes = null);

public static class HomeSpanStates
{
    public const string Succeeded = "succeeded";
    public const string Warning = "warning";
    public const string Failed = "failed";
    public const string Running = "running";
    public const string Planned = "planned";
}

/// <param name="EndUtc">The end; for a planned span the estimated end (null: unknown).</param>
public sealed record HomeSpanDto(DateTimeOffset StartUtc, DateTimeOffset? EndUtc, string State, Guid? SessionId = null);

/// <summary>Something that runs in the next 24 hours.</summary>
/// <param name="Kind">backup, tape, sql-full, sql-system, sql-log or rebalance.</param>
/// <param name="StartUtc">When it starts (null: after another job, <see cref="After"/>).</param>
/// <param name="EstimatedDuration">The median of its last finished runs (null: no history).</param>
/// <param name="RepeatMinutes">It repeats every so many minutes (one line for SQL log backups).</param>
public sealed record HomePlannedDto(
    DateTimeOffset? StartUtc,
    string Name,
    string Kind,
    Guid? JobId,
    string? Detail,
    TimeSpan? EstimatedDuration,
    string? After = null,
    int? RepeatMinutes = null);

/// <param name="GrowthPerWeekBytes">How much more it holds than a week ago (over fewer days while the history is shorter); null: no history yet.</param>
/// <param name="DaysLeft">Days until it is full at that growth (null: not growing, or no history).</param>
/// <param name="HistoryDays">Days of space history behind the growth.</param>
public sealed record HomeRepositoryDto(
    Guid Id,
    string Name,
    string State,
    long TotalBytes,
    long FreeBytes,
    long? GrowthPerWeekBytes,
    double? DaysLeft,
    int HistoryDays,
    string? LastError,
    IReadOnlyList<HomeRepositoryDto> Extents);

/// <param name="Kind">connections, proxies, storage, tape or agents.</param>
/// <param name="State">ok, warning or error.</param>
/// <param name="Problem">What is not ok, in a few words.</param>
public sealed record HomeInfraRowDto(string Kind, string Name, int Ok, int Total, string State, string? Problem, string Link);

public sealed record HomeRestorePointAgeDto(int Under24Hours, int OneToThreeDays, int ThreeToSevenDays, int Older, int NoPoint, IReadOnlyList<HomeVmAgeDto> Oldest);

public sealed record HomeVmAgeDto(string VmNativeId, string VmName, DateTimeOffset? LatestUtc);

public sealed record HomeTapeDto(IReadOnlyList<TapeLibraryDto> Libraries, IReadOnlyList<HomeTapePoolDto> Pools, int PendingRequests, HomePlannedDto? Next);

public sealed record HomeTapePoolDto(Guid Id, string Name, string Library, int Usable);

/// <param name="LogLate">The log backups are more than two intervals late.</param>
public sealed record HomeSqlServerDto(string VmName, string Job, DateTimeOffset? LastRunUtc, string? LastResult, DateTimeOffset? NextLogUtc, DateTimeOffset? NextFullUtc, bool LogLate, string? LastMessage);
