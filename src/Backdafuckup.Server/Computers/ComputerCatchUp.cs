using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Computers;

/// <summary>
/// Backs up computers that were off at a job's scheduled time once their agent is online again, until the next scheduled
/// run (the job's "catch-up"); with <see cref="ComputerBackupSettings.CatchUpAfterFailures"/> also those whose backup failed
/// otherwise. Called by the job scheduler at every tick.
/// </summary>
public sealed class ComputerCatchUp(IDbContextFactory<AppDbContext> dbFactory, AgentService agents, SessionQueue queue, TimeProvider time, ILogger<ComputerCatchUp> logger)
{
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var jobs = await db.Jobs.AsNoTracking().Include(j => j.Objects)
            .Where(j => j.Enabled && j.Schedule.Kind != ScheduleKind.None && j.Computer.CatchUp && j.Connection.Kind == HypervisorKind.Computers)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs)
        {
            if (await DueAsync(db, job, now, cancellationToken).ConfigureAwait(false) is not { Count: > 0 } due)
            {
                continue;
            }

            try
            {
                await queue.EnqueueBackupAsync(job.Id, SessionRunMode.Incremental, Trigger, cancellationToken, due).ConfigureAwait(false);
                logger.LogInformation("Job {Job}: catching up {Count} computer(s) that were off{Failed} at the scheduled run.", job.Name, due.Count,
                    job.Computer.CatchUpAfterFailures ? " or failed" : "");
            }
            catch (InvalidOperationException ex)
            {
                logger.LogDebug("Job {Job}: catch-up not queued: {Reason}", job.Name, ex.Message);
            }
        }
    }

    /// <summary>What a catch-up session is triggered by (its name says "catch-up of …").</summary>
    public const string Trigger = "Catch-up";

    /// <summary>
    /// The job's computers due for a catch-up: the scheduled run since the last due time took place and is over, the computer
    /// has no restore point of the job since then, its agent is online, and it was tried fewer than the job's retries plus two
    /// times since then (the scheduled run, and the catch-ups). Its last try found it off; or, with
    /// <see cref="ComputerBackupSettings.CatchUpAfterFailures"/>, it failed otherwise. A try stopped by a user is left alone.
    /// </summary>
    internal async Task<List<string>?> DueAsync(AppDbContext db, BackupJob job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ScheduleCalculator.Previous(job.Schedule, now) is not { } since)
        {
            return null;
        }

        var sessions = await db.Sessions.AsNoTracking().Where(s => s.JobId == job.Id && s.CreatedUtc >= since)
            .Select(s => new { s.Id, s.State, s.CreatedUtc }).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (sessions.Count == 0 || sessions.Any(s => s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping))
        {
            return null;
        }

        var objectIds = job.Objects.Select(o => o.NativeId).ToList();
        var backedUp = (await db.RestorePoints.AsNoTracking()
            .Where(r => r.JobId == job.Id && r.CreatedUtc >= since && r.State == RestorePointState.Available && objectIds.Contains(r.VmNativeId))
            .Select(r => r.VmNativeId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var sessionIds = sessions.Select(s => s.Id).ToList();
        var tries = await db.SessionTasks.AsNoTracking().Where(t => sessionIds.Contains(t.SessionId))
            .Select(t => new { t.ObjectNativeId, t.SessionId, t.State, t.Offline }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var attempts = tries.GroupBy(t => t.ObjectNativeId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var last = tries.GroupBy(t => t.ObjectNativeId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(t => sessions.First(s => s.Id == t.SessionId).CreatedUtc)!, StringComparer.Ordinal);

        // Off at its last try: caught up. Failed otherwise, or not tried at all: only when the job says so. Stopped: left alone.
        var failures = job.Computer.CatchUpAfterFailures;
        bool Wanted(string nativeId) => last.TryGetValue(nativeId, out var tried)
            ? tried.State != SessionState.Stopped && (tried.Offline || failures)
            : failures;
        var computers = await db.Computers.AsNoTracking().Where(c => objectIds.Contains(c.NativeId))
            .Select(c => new { c.NativeId, c.AgentId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. computers
            .Where(c => !backedUp.Contains(c.NativeId) && c.AgentId is { } agent && agents.IsOnline(agent) && attempts.GetValueOrDefault(c.NativeId) < job.RetryCount + 2
                        && Wanted(c.NativeId))
            .OrderBy(c => objectIds.IndexOf(c.NativeId))
            .Select(c => c.NativeId)];
    }
}
