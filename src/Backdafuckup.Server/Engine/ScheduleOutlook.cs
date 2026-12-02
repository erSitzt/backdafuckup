using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.ScaleOut;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// What runs when: the occurrences of the backup and tape jobs' schedules, the SQL Server backups and the scale-out
/// rebalance windows in a span of time, each with an estimated duration from the job's last runs. Maintenance runs after
/// events (retention, deletes), so it has no plan of its own.
/// </summary>
public static class ScheduleOutlook
{
    /// <summary>How many of a job's last finished runs make its estimated duration (their median).</summary>
    public const int RunsForEstimate = 5;

    /// <summary>The occurrences of a schedule in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>).</summary>
    public static IEnumerable<DateTimeOffset> Occurrences(JobSchedule schedule, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var after = fromUtc.AddTicks(-1);
        for (var i = 0; i < 400 && ScheduleCalculator.Next(schedule, after) is { } next && next < toUtc; i++)
        {
            yield return next;
            after = next;
        }
    }

    /// <summary>The median of the durations given (null: none).</summary>
    public static TimeSpan? Median(IReadOnlyList<TimeSpan> durations)
    {
        ArgumentNullException.ThrowIfNull(durations);
        if (durations.Count == 0)
        {
            return null;
        }

        var sorted = durations.Order().ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
    }

    /// <summary>
    /// Each job's estimated duration: the median of its last whole runs that succeeded (with or without warnings); failed runs
    /// and retries of some VMs would distort it.
    /// </summary>
    public static async Task<Dictionary<Guid, TimeSpan>> EstimatesAsync(AppDbContext db, IReadOnlyCollection<Guid> jobIds, SessionKind kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var runs = await db.Sessions.AsNoTracking()
            .Where(s => s.Kind == kind && s.JobId != null && jobIds.Contains(s.JobId.Value) && s.StartedUtc != null && s.EndedUtc != null
                        && (s.State == SessionState.Succeeded || s.State == SessionState.Warning) && (kind != SessionKind.Backup || s.Parameters == null))
            .OrderByDescending(s => s.StartedUtc)
            .Select(s => new { JobId = s.JobId!.Value, s.StartedUtc, s.EndedUtc })
            .Take(jobIds.Count * 20 + 50)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<Guid, TimeSpan>();
        foreach (var group in runs.GroupBy(r => r.JobId))
        {
            if (Median([.. group.Take(RunsForEstimate).Select(r => r.EndedUtc!.Value - r.StartedUtc!.Value)]) is { } median)
            {
                result[group.Key] = median;
            }
        }

        return result;
    }

    /// <summary>Everything planned from <paramref name="fromUtc"/> to <paramref name="toUtc"/>, by start (after-job tape copies last).</summary>
    public static async Task<List<HomePlannedDto>> PlannedAsync(AppDbContext db, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var planned = new List<HomePlannedDto>();

        // Backup jobs.
        var jobs = await db.Jobs.AsNoTracking().Include(j => j.Objects).Include(j => j.Repository).Include(j => j.Connection)
            .Where(j => j.Enabled).ToListAsync(cancellationToken).ConfigureAwait(false);
        var backupEstimates = await EstimatesAsync(db, [.. jobs.Select(j => j.Id)], SessionKind.Backup, cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.Schedule.Kind != ScheduleKind.None))
        {
            var objects = job.Connection?.Kind == HypervisorKind.Kubernetes ? "namespace(s)" : "VM(s)";
            var detail = $"{job.Objects.Count} {objects} · {job.Repository?.Name}{(job.FromStorageSnapshots ? " · storage snapshots" : string.Empty)}";
            planned.AddRange(Occurrences(job.Schedule, fromUtc, toUtc).Select(at =>
                new HomePlannedDto(at, job.Name, "backup", job.Id, detail, backupEstimates.TryGetValue(job.Id, out var d) ? d : null)));
        }

        // SQL Server backups: fulls and system databases at their times, logs as one line per job.
        var sqlJobs = jobs.Where(j => j.AnySqlLogBackup()).ToDictionary(j => j.Id);
        if (sqlJobs.Count > 0)
        {
            var sqlIds = sqlJobs.Keys.ToList();
            var schedules = await db.SqlBackupSchedules.AsNoTracking().Where(s => sqlIds.Contains(s.JobId)).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var group in schedules.Where(s => sqlJobs[s.JobId].HasSqlLogBackup(s.VmNativeId)).GroupBy(s => s.JobId))
            {
                var job = sqlJobs[group.Key];
                var servers = $"{group.Count()} server(s)";
                if (group.Min(s => s.NextLogUtc) is { } log && log < toUtc)
                {
                    // The shortest interval of the job's VMs: the line repeats at least that often.
                    var every = group.Min(s => job.SettingsFor(s.VmNativeId).SqlLogIntervalMinutes);
                    planned.Add(new HomePlannedDto(log < fromUtc ? fromUtc : log, $"SQL log backups · {job.Name}", "sql-log", job.Id, servers, null, RepeatMinutes: every));
                }

                if (group.Min(s => s.NextFullUtc) is { } full && full >= fromUtc && full < toUtc)
                {
                    planned.Add(new HomePlannedDto(full, $"SQL full backups · {job.Name}", "sql-full", job.Id, servers, null));
                }

                if (group.Min(s => s.NextSystemUtc) is { } system && system >= fromUtc && system < toUtc)
                {
                    planned.Add(new HomePlannedDto(system, $"SQL system databases · {job.Name}", "sql-system", job.Id, servers, null));
                }
            }
        }

        // Tape jobs: on their schedule, or after a backup job.
        var tapeJobs = await db.TapeJobs.AsNoTracking().Where(t => t.Enabled).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (tapeJobs.Count > 0)
        {
            var pools = await db.MediaPools.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken).ConfigureAwait(false);
            var tapeEstimates = await EstimatesAsync(db, [.. tapeJobs.Select(t => t.Id)], SessionKind.TapeBackup, cancellationToken).ConfigureAwait(false);
            var jobNames = await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);
            foreach (var tape in tapeJobs)
            {
                var detail = $"pool {pools.GetValueOrDefault(tape.PoolId) ?? "?"}";
                var estimate = tapeEstimates.TryGetValue(tape.Id, out var d) ? d : (TimeSpan?)null;
                if (tape.AfterJobId is { } after)
                {
                    planned.Add(new HomePlannedDto(null, tape.Name, "tape", tape.Id, detail, estimate, After: jobNames.GetValueOrDefault(after) ?? "another job"));
                }
                else if (tape.Schedule.Kind != ScheduleKind.None)
                {
                    planned.AddRange(Occurrences(tape.Schedule, fromUtc, toUtc).Select(at => new HomePlannedDto(at, tape.Name, "tape", tape.Id, detail, estimate)));
                }
            }
        }

        // Backup copy jobs: on their schedule, or after their backup jobs.
        var copyJobs = await db.CopyJobs.AsNoTracking().Where(c => c.Enabled).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (copyJobs.Count > 0)
        {
            var copyIds = copyJobs.Select(c => c.Id).ToList();
            var runs = await db.Sessions.AsNoTracking()
                .Where(s => s.Kind == SessionKind.Copy && s.CopyJobId != null && copyIds.Contains(s.CopyJobId.Value) && s.StartedUtc != null && s.EndedUtc != null
                            && (s.State == SessionState.Succeeded || s.State == SessionState.Warning))
                .OrderByDescending(s => s.StartedUtc).Select(s => new { JobId = s.CopyJobId!.Value, s.StartedUtc, s.EndedUtc })
                .Take(copyIds.Count * 20 + 50).ToListAsync(cancellationToken).ConfigureAwait(false);
            var repositories = await db.Repositories.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken).ConfigureAwait(false);
            foreach (var copy in copyJobs)
            {
                var detail = $"into {repositories.GetValueOrDefault(copy.TargetRepositoryId) ?? "?"}" + (copy.Window is { } w ? $" · {w.Start}–{w.End}" : string.Empty);
                var estimate = Median([.. runs.Where(r => r.JobId == copy.Id).Take(RunsForEstimate).Select(r => r.EndedUtc!.Value - r.StartedUtc!.Value)]);
                if (copy.Mode == CopyJobMode.Immediate)
                {
                    planned.Add(new HomePlannedDto(null, copy.Name, "copy", copy.Id, detail, estimate, After: "its backup jobs"));
                }
                else if (copy.Schedule.Kind != ScheduleKind.None)
                {
                    planned.AddRange(Occurrences(copy.Schedule, fromUtc, toUtc).Select(at => new HomePlannedDto(at, copy.Name, "copy", copy.Id, detail, estimate)));
                }
            }
        }

        // Scale-out rebalance windows.
        var scaleOuts = await db.Repositories.AsNoTracking().Where(r => r.ScaleOutSettings != null).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var scaleOut in scaleOuts.Where(r => r.ScaleOutSettings is { AutoRebalance: true }))
        {
            if (ScaleOutWindows.CurrentOrNext(scaleOut.ScaleOutSettings!.Window, fromUtc) is { } window && window.Start < toUtc)
            {
                planned.Add(new HomePlannedDto(window.Start, $"Rebalance window · {scaleOut.Name}", "rebalance", scaleOut.Id,
                    "moves chains if an extent runs low or the extents are unequal", window.End - window.Start));
            }
        }

        return [.. planned.OrderBy(p => p.StartUtc ?? DateTimeOffset.MaxValue).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }
}
