using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Computers;

/// <summary>
/// Backs up computers that were off at a job's scheduled time once their agent is online again, until the next scheduled
/// run (the job's "catch-up"). Called by the job scheduler at every tick.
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
                logger.LogInformation("Job {Job}: catching up {Count} computer(s) that were off at the scheduled run.", job.Name, due.Count);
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
    /// times since then (the scheduled run, and the catch-ups).
    /// </summary>
    internal async Task<List<string>?> DueAsync(AppDbContext db, BackupJob job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ScheduleCalculator.Previous(job.Schedule, now) is not { } since)
        {
            return null;
        }

        var sessions = await db.Sessions.AsNoTracking().Where(s => s.JobId == job.Id && s.CreatedUtc >= since)
            .Select(s => new { s.Id, s.State }).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (sessions.Count == 0 || sessions.Any(s => s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping))
        {
            return null;
        }

        var objectIds = job.Objects.Select(o => o.NativeId).ToList();
        var backedUp = (await db.RestorePoints.AsNoTracking()
            .Where(r => r.JobId == job.Id && r.CreatedUtc >= since && r.State == RestorePointState.Available && objectIds.Contains(r.VmNativeId))
            .Select(r => r.VmNativeId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var sessionIds = sessions.Select(s => s.Id).ToList();
        var attempts = await db.SessionTasks.AsNoTracking().Where(t => sessionIds.Contains(t.SessionId))
            .GroupBy(t => t.ObjectNativeId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var computers = await db.Computers.AsNoTracking().Where(c => objectIds.Contains(c.NativeId))
            .Select(c => new { c.NativeId, c.AgentId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. computers
            .Where(c => !backedUp.Contains(c.NativeId) && c.AgentId is { } agent && agents.IsOnline(agent) && attempts.GetValueOrDefault(c.NativeId) < job.RetryCount + 2)
            .OrderBy(c => objectIds.IndexOf(c.NativeId))
            .Select(c => c.NativeId)];
    }
}
