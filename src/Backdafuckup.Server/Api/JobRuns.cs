using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>
/// The runs (sessions) of backup and copy jobs: the newest one, which the job list opens, and where a run stands among
/// its job's runs, to step through them.
/// </summary>
internal static class JobRuns
{
    /// <summary>The newest backup session of each backup job (or of the one given).</summary>
    public static async Task<Dictionary<Guid, Guid>> LastBackupRunsAsync(AppDbContext db, Guid? jobId, CancellationToken cancellationToken)
    {
        var sessions = db.Sessions.AsNoTracking().Where(s => s.Kind == SessionKind.Backup && s.JobId != null);
        if (jobId is { } id)
        {
            sessions = sessions.Where(s => s.JobId == id);
        }

        return (await sessions.GroupBy(s => s.JobId!.Value)
                .Select(g => new { JobId = g.Key, Id = g.OrderByDescending(s => s.CreatedUtc).Select(s => s.Id).First() })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(r => r.JobId, r => r.Id);
    }

    /// <summary>The newest session of each copy job.</summary>
    public static async Task<Dictionary<Guid, Guid>> LastCopyRunsAsync(AppDbContext db, CancellationToken cancellationToken) =>
        (await db.Sessions.AsNoTracking().Where(s => s.Kind == SessionKind.Copy && s.CopyJobId != null)
                .GroupBy(s => s.CopyJobId!.Value)
                .Select(g => new { JobId = g.Key, Id = g.OrderByDescending(s => s.CreatedUtc).Select(s => s.Id).First() })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(r => r.JobId, r => r.Id);

    /// <summary>
    /// Where a run of a backup job, a copy job or a day of a job's SQL Server backups stands among the job's sessions of
    /// that kind; null for any other session.
    /// </summary>
    public static async Task<SessionJobRunsDto?> PlaceAsync(AppDbContext db, SessionEntity session, CancellationToken cancellationToken)
    {
        IQueryable<SessionEntity> runs;
        bool copyJob;
        Guid? jobId;
        if (session.Kind == SessionKind.Copy && session.CopyJobId is { } copyJobId)
        {
            runs = db.Sessions.AsNoTracking().Where(s => s.Kind == SessionKind.Copy && s.CopyJobId == copyJobId);
            copyJob = true;
            jobId = await db.CopyJobs.AnyAsync(j => j.Id == copyJobId, cancellationToken).ConfigureAwait(false) ? copyJobId : null;
        }
        else if (session.Kind is SessionKind.Backup or SessionKind.SqlBackup && session.JobId is { } backupJobId)
        {
            var kind = session.Kind;
            runs = db.Sessions.AsNoTracking().Where(s => s.Kind == kind && s.JobId == backupJobId);
            copyJob = false;
            jobId = await db.Jobs.AnyAsync(j => j.Id == backupJobId, cancellationToken).ConfigureAwait(false) ? backupJobId : null;
        }
        else
        {
            return null;
        }

        // In the order they were queued.
        var created = session.CreatedUtc;
        var older = runs.Where(s => s.CreatedUtc < created);
        var newer = runs.Where(s => s.CreatedUtc > created);
        var count = await runs.CountAsync(cancellationToken).ConfigureAwait(false);
        var before = await older.CountAsync(cancellationToken).ConfigureAwait(false);
        var previous = await older.OrderByDescending(s => s.CreatedUtc)
            .Select(s => new { s.Id, s.CreatedUtc, s.StartedUtc }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var next = await newer.OrderBy(s => s.CreatedUtc)
            .Select(s => new { s.Id, s.CreatedUtc, s.StartedUtc }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new SessionJobRunsDto(
            jobId, copyJob, before + 1, count,
            previous?.Id, previous is null ? null : previous.StartedUtc ?? previous.CreatedUtc,
            next?.Id, next is null ? null : next.StartedUtc ?? next.CreatedUtc);
    }
}
