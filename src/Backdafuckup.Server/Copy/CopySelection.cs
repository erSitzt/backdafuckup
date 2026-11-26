using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Sql;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Copy;

/// <summary>What a run of a copy job copies, and what it leaves out because the copy job's retention would not keep it.</summary>
public sealed record CopySelectionResult(IReadOnlyList<RestorePointEntity> ToCopy, IReadOnlyList<RestorePointEntity> NotKept);

/// <summary>The SQL Server backups a run copies, and those the copies' point-in-time window does not need.</summary>
public sealed record CopySqlSelection(IReadOnlyList<SqlBackupEntity> ToCopy, IReadOnlyList<SqlBackupEntity> NotKept);

/// <summary>
/// Decides what a copy job still has to copy: the available restore points of its backup jobs (in whichever repository
/// they are, except the target) that it has neither copied nor left out yet. Of those, only the ones its own retention
/// would keep next to the copies it has: a first run of a job with 14 points into a copy job that keeps 7 copies 7 (plus
/// weekly, monthly and yearly ones), not 14 to delete 7 of them right away. Oldest first, so each mostly reuses the
/// chunks of the one before.
/// </summary>
public static class CopySelection
{
    /// <summary>Which restore points form one object's history: a namespace's name is unique only in its cluster.</summary>
    public static string ObjectKey(string platformId, string vmNativeId) => platformId + "\n" + vmNativeId;

    public static async Task<CopySelectionResult> SelectAsync(AppDbContext db, CopyJobEntity job, IReadOnlyCollection<Guid> targetRepositoryIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(job);
        var candidates = await Candidates(db, job, targetRepositoryIds).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return new CopySelectionResult([], []);
        }

        var objects = candidates.Select(c => c.VmNativeId).Distinct().ToList();
        var copies = await db.RestorePoints.AsNoTracking()
            .Where(r => r.CopyJobId == job.Id && r.State == RestorePointState.Available && objects.Contains(r.VmNativeId))
            .Select(r => new { r.PlatformId, r.VmNativeId, r.CreatedUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var zone = ScheduleCalculator.FindZone(job.Schedule.TimeZoneId);
        var policy = job.Retention();
        var toCopy = new List<RestorePointEntity>();
        var notKept = new List<RestorePointEntity>();
        foreach (var group in candidates.GroupBy(c => ObjectKey(c.PlatformId, c.VmNativeId)))
        {
            var all = group.Select(c => new Entry(c, c.CreatedUtc))
                .Concat(copies.Where(c => ObjectKey(c.PlatformId, c.VmNativeId) == group.Key).Select(c => new Entry(null, c.CreatedUtc)))
                .ToList();
            var keep = RetentionPlanner.Keep(all, e => e.CreatedUtc, policy, zone);
            foreach (var entry in all.Where(e => e.Source is not null))
            {
                (keep.ContainsKey(entry) ? toCopy : notKept).Add(entry.Source!);
            }
        }

        return new CopySelectionResult([.. toCopy.OrderBy(p => p.CreatedUtc)], notKept);
    }

    /// <summary>
    /// The SQL Server backups of the source jobs the copies need for point-in-time restores: those the window of the
    /// copy job's newest N restore points (copies, and those this run copies) covers, by the same rule as SQL retention.
    /// </summary>
    public static async Task<CopySqlSelection> SelectSqlAsync(
        AppDbContext db, CopyJobEntity job, IReadOnlyCollection<Guid> targetRepositoryIds, IReadOnlyList<RestorePointEntity> pointsToCopy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(pointsToCopy);
        if (!job.IncludeSqlBackups)
        {
            return new CopySqlSelection([], []);
        }

        var candidates = await SqlCandidates(db, job, targetRepositoryIds).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return new CopySqlSelection([], []);
        }

        var vms = candidates.Select(c => c.VmNativeId).Distinct().ToList();
        var copyPoints = await db.RestorePoints.AsNoTracking()
            .Where(r => r.CopyJobId == job.Id && r.State == RestorePointState.Available && vms.Contains(r.VmNativeId))
            .Select(r => new { r.PlatformId, r.VmNativeId, r.CreatedUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var copies = await db.SqlBackups.AsNoTracking()
            .Where(b => b.CopyJobId == job.Id && b.State == SqlBackupState.Available && vms.Contains(b.VmNativeId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var toCopy = new List<SqlBackupEntity>();
        var notKept = new List<SqlBackupEntity>();
        foreach (var group in candidates.GroupBy(c => ObjectKey(c.PlatformId, c.VmNativeId)))
        {
            var times = copyPoints.Where(p => ObjectKey(p.PlatformId, p.VmNativeId) == group.Key).Select(p => p.CreatedUtc)
                .Concat(pointsToCopy.Where(p => ObjectKey(p.PlatformId, p.VmNativeId) == group.Key).Select(p => p.CreatedUtc));
            var all = copies.Where(c => ObjectKey(c.PlatformId, c.VmNativeId) == group.Key).Concat(group).ToList();
            var keep = SqlRetentionWindow.Start(times, job.RetentionPoints, all) is { } start ? SqlRetentionWindow.Keep(all, start) : [.. all.Select(b => b.Id)];
            foreach (var backup in group)
            {
                (keep.Contains(backup.Id) ? toCopy : notKept).Add(backup);
            }
        }

        return new CopySqlSelection([.. toCopy.OrderBy(b => b.CreatedUtc)], notKept);
    }

    /// <summary>Whether the copy job has restore points or SQL Server backups left to copy (or to leave out).</summary>
    public static async Task<bool> HasPendingAsync(AppDbContext db, CopyJobEntity job, IReadOnlyCollection<Guid> targetRepositoryIds, CancellationToken cancellationToken) =>
        await Candidates(db, job, targetRepositoryIds).AnyAsync(cancellationToken).ConfigureAwait(false)
        || (job.IncludeSqlBackups && await SqlCandidates(db, job, targetRepositoryIds).AnyAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>How many restore points are left, and since when the oldest of them waits.</summary>
    public static async Task<(int Count, DateTimeOffset? OldestUtc)> PendingAsync(AppDbContext db, CopyJobEntity job, IReadOnlyCollection<Guid> targetRepositoryIds, CancellationToken cancellationToken)
    {
        var pending = await Candidates(db, job, targetRepositoryIds).Select(r => r.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        return (pending.Count, pending.Count == 0 ? null : pending.Min());
    }

    private static IQueryable<RestorePointEntity> Candidates(AppDbContext db, CopyJobEntity job, IReadOnlyCollection<Guid> targetRepositoryIds)
    {
        var sources = job.SourceJobIds.ToList();
        var targets = targetRepositoryIds.ToList();
        var copyJobId = job.Id;
        return db.RestorePoints.AsNoTracking()
            .Where(r => r.JobId != null && sources.Contains(r.JobId.Value) && r.State == RestorePointState.Available
                        && r.CopyJobId == null && r.ImportedFromTapeCopyId == null && !targets.Contains(r.RepositoryId)
                        && !db.CopyJobItems.Any(i => i.CopyJobId == copyJobId && i.Kind == CopyItemKind.RestorePoint && i.SourceId == r.Id
                                                     && (i.State == CopyItemState.Copied || i.State == CopyItemState.Skipped)));
    }

    private static IQueryable<SqlBackupEntity> SqlCandidates(AppDbContext db, CopyJobEntity job, IReadOnlyCollection<Guid> targetRepositoryIds)
    {
        var sources = job.SourceJobIds.ToList();
        var targets = targetRepositoryIds.ToList();
        var copyJobId = job.Id;
        return db.SqlBackups.AsNoTracking()
            .Where(b => b.JobId != null && sources.Contains(b.JobId.Value) && b.State == SqlBackupState.Available
                        && b.CopyJobId == null && !targets.Contains(b.RepositoryId)
                        && !db.CopyJobItems.Any(i => i.CopyJobId == copyJobId && i.Kind == CopyItemKind.SqlBackup && i.SourceId == b.Id
                                                     && (i.State == CopyItemState.Copied || i.State == CopyItemState.Skipped)));
    }

    /// <summary>A source restore point, or (without one) a copy the job has: compared by reference.</summary>
    private sealed class Entry(RestorePointEntity? source, DateTimeOffset createdUtc)
    {
        public RestorePointEntity? Source { get; } = source;

        public DateTimeOffset CreatedUtc { get; } = createdUtc;
    }
}
