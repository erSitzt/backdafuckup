using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.ScaleOut;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Backdafuckup.Server.Copy;

/// <summary>
/// When copy jobs run. A backup job's run (or a SQL Server backup run) only marks its immediate copy jobs as triggered;
/// the scheduler starts them when their window is open, nothing of them is queued or running, and the last run started
/// at least <see cref="EngineOptions.CopyMinInterval"/> ago, so a burst of runs becomes one copy. Scheduled copy jobs run
/// on their schedule. Either kind continues in its window after a pause, and an immediate one with work left (a target
/// that was offline, a failed attempt) runs again every <see cref="EngineOptions.CopyCatchUpInterval"/>.
/// </summary>
public static class CopyTriggers
{
    public static Task<int> BackupJobFinishedAsync(AppDbContext db, Guid jobId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.CopyJobs.Where(j => j.Enabled && j.Mode == CopyJobMode.Immediate && j.SourceJobIds.Contains(jobId))
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.TriggeredUtc, now), cancellationToken);

    /// <summary>SQL Server backups committed for a job: its immediate copy jobs that copy SQL Server backups run next.</summary>
    public static Task<int> SqlBackupsCommittedAsync(AppDbContext db, Guid jobId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.CopyJobs.Where(j => j.Enabled && j.Mode == CopyJobMode.Immediate && j.IncludeSqlBackups && j.SourceJobIds.Contains(jobId))
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.TriggeredUtc, now), cancellationToken);

    public static async Task TickAsync(AppDbContext db, SessionQueue queue, EngineOptions options, DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(options);
        // Not tracked: a backup that ends meanwhile stamps TriggeredUtc; what the tick changes is written field by field.
        var jobs = await db.CopyJobs.AsNoTracking().Where(j => j.Enabled).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (jobs.Count == 0)
        {
            return;
        }

        var active = (await db.Sessions
            .Where(s => s.Kind == SessionKind.Copy && s.CopyJobId != null && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping))
            .Select(s => s.CopyJobId!.Value).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        foreach (var job in jobs)
        {
            var (nextRun, resume) = (job.NextRunUtc, job.ResumePending);
            var windowOpen = job.Window is not { } window || ScaleOutWindows.EndIfInside(window, now) is not null;
            string? reason = null;
            if (job.Mode == CopyJobMode.Scheduled && job.Schedule.Kind != ScheduleKind.None)
            {
                if (job.NextRunUtc is null)
                {
                    job.NextRunUtc = ScheduleCalculator.Next(job.Schedule, now);
                }
                else if (job.NextRunUtc <= now)
                {
                    var due = job.NextRunUtc.Value;
                    job.NextRunUtc = ScheduleCalculator.Next(job.Schedule, now);
                    if (now - due > options.MisfireGrace)
                    {
                        logger.LogWarning("Copy job {Job}: missed run at {Due} was skipped (server was not running).", job.Name, due);
                    }
                    else if (windowOpen)
                    {
                        reason = "Schedule";
                    }
                    else
                    {
                        job.ResumePending = true; // runs when its window opens
                    }
                }
            }
            else if (job.Mode == CopyJobMode.Immediate && job.TriggeredUtc is not null && windowOpen
                     && (job.LastRunUtc is null || now - job.LastRunUtc >= options.CopyMinInterval))
            {
                reason = "After a backup";
            }

            if (reason is null && job.ResumePending && windowOpen)
            {
                reason = "Continues in its window";
            }

            if (reason is null && job.Mode == CopyJobMode.Immediate && windowOpen && !active.Contains(job.Id)
                && (job.LastRunUtc is null || now - job.LastRunUtc >= options.CopyCatchUpInterval)
                && await CopySelection.HasPendingAsync(db, job, await RepositoryGroups.MembersAsync(db, job.TargetRepositoryId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
            {
                reason = "Catching up";
            }

            if (job.NextRunUtc != nextRun || job.ResumePending != resume)
            {
                await db.CopyJobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(
                    u => u.SetProperty(j => j.NextRunUtc, job.NextRunUtc).SetProperty(j => j.ResumePending, job.ResumePending), cancellationToken).ConfigureAwait(false);
            }

            if (reason is null || active.Contains(job.Id))
            {
                continue;
            }

            try
            {
                await queue.EnqueueCopyAsync(job.Id, reason, cancellationToken).ConfigureAwait(false);
                active.Add(job.Id);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogInformation("Copy job {Job}: run not queued: {Reason}", job.Name, ex.Message);
            }
        }
    }
}
