using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>
/// What a repository holds, per job and object, and deleting whole backups from it (spec 2026-12-15-1848).
/// </summary>
public static class RepositoryContentEndpoints
{
    public static void MapRepositoryContentEndpoints(this WebApplication app)
    {
        var repositories = app.MapGroup("/api/repositories");
        repositories.MapGet("/{id:guid}/contents", async (Guid id, AppDbContext db, CancellationToken ct) =>
                await RepositoryContents.LoadAsync(db, id, ct) is { } contents ? Results.Ok(contents) : Results.NotFound())
            .WithDescription(
                "What a repository holds: totals (restore points, objects, SQL Server backups, ≈ stored bytes, logical bytes), its last maintenance, " +
                "and its backups per backup job, copy job and 'none' (restore points of deleted jobs), each with its VMs, computers or namespaces. " +
                "Only available restore points count; a scale-out repository counts all its extents.");

        repositories.MapPost("/{id:guid}/delete-backups/preview", async (Guid id, DeleteBackupsDto request, AppDbContext db, CancellationToken ct) =>
            {
                if (BackupDeletions.Validate(request) is { } problem)
                {
                    return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
                }

                if (!await db.Repositories.AnyAsync(r => r.Id == id, ct))
                {
                    return Results.NotFound();
                }

                var plan = await BackupDeletions.PlanAsync(db, id, request, ct);
                return Results.Ok(new DeleteBackupsPreviewDto(plan.Points.Count, plan.StoredBytes, plan.Skipped, plan.SqlBackups.Count));
            })
            .WithDescription(
                "What deleting backups from the repository would do: the restore points of a backup job (jobId), of a copy job (copyJobId) or without a job " +
                "(withoutJob), optionally of one object (objectNativeId, scope for namespaces and computers), with their ≈ stored size and those it keeps and why. " +
                "SQL Server backups go with them when no job keeps them any more (without a job, or of a removed copy job); a job's own follow its SQL retention.");

        repositories.MapPost("/{id:guid}/delete-backups", async (Guid id, DeleteBackupsDto request, AppDbContext db, SessionQueue queue, CancellationToken ct) =>
            {
                if (BackupDeletions.Validate(request) is { } problem)
                {
                    return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
                }

                if (!await db.Repositories.AnyAsync(r => r.Id == id, ct))
                {
                    return Results.NotFound();
                }

                var plan = await BackupDeletions.PlanAsync(db, id, request, ct);
                var changed = (request.ExpectedCount is { } expected && expected != plan.Points.Count)
                    || (request.ExpectedSqlBackups is { } expectedSql && expectedSql != plan.SqlBackups.Count);
                if (changed)
                {
                    var before = BackupDeletions.Describe(request.ExpectedCount ?? plan.Points.Count, request.ExpectedSqlBackups ?? plan.SqlBackups.Count);
                    return Results.Problem(
                        $"The backups changed since the preview: {BackupDeletions.Describe(plan.Points.Count, plan.SqlBackups.Count)} to delete now instead of {before}. " +
                        "Look at the preview again.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                if (plan.Points.Count == 0 && plan.SqlBackups.Count == 0)
                {
                    return Results.Problem(
                        plan.Skipped.Count == 0 ? "There is nothing to delete." : $"All {plan.Skipped.Count} backup(s) are kept: {plan.Skipped[0].Reason}",
                        statusCode: StatusCodes.Status409Conflict);
                }

                return Results.Ok(await BackupDeletions.StartAsync(db, queue, plan, ct));
            })
            .WithDescription(
                "Deletes backups from the repository (the same choice as the preview; expectedCount and expectedSqlBackups: the counts the preview showed, " +
                "else 409). The backups leave the lists at once; a maintenance session per repository or extent deletes them and then removes the data no " +
                "other backup uses. It runs when no backup runs.");
    }
}

/// <summary>The contents of a repository, grouped like the Backups page: backup jobs, copy jobs, then "Without job".</summary>
internal static class RepositoryContents
{
    public static async Task<RepositoryContentsDto?> LoadAsync(AppDbContext db, Guid id, CancellationToken cancellationToken)
    {
        var repository = await db.Repositories.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (repository is null)
        {
            return null;
        }

        // A scale-out repository is its extents; any other repository (an extent too) only itself.
        var extents = repository.Kind == RepositoryKind.ScaleOut
            ? await db.Repositories.AsNoTracking().Where(r => r.ScaleOutId == id).ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken).ConfigureAwait(false)
            : null;
        List<Guid> members = extents is null ? [id] : [.. extents.Keys];

        var points = await db.RestorePoints.AsNoTracking()
            .Where(r => members.Contains(r.RepositoryId) && r.State == RestorePointState.Available)
            .GroupBy(r => new { r.JobId, r.CopyJobId, r.VmNativeId, Scope = r.ObjectKind != RestorePointObjectKinds.Vm ? r.PlatformId : null, r.RepositoryId })
            .Select(g => new
            {
                g.Key.JobId,
                g.Key.CopyJobId,
                g.Key.VmNativeId,
                g.Key.Scope,
                g.Key.RepositoryId,
                Count = g.Count(),
                Stored = g.Sum(r => r.NewStoredBytes),
                Logical = g.Sum(r => r.LogicalBytes),
                Oldest = g.Min(r => r.CreatedUtc),
                Newest = g.Max(r => r.CreatedUtc),
                Latest = g.OrderByDescending(r => r.CreatedUtc).Select(r => new { r.VmName, r.JobName, r.ObjectKind }).First(),
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var sql = await db.SqlBackups.AsNoTracking()
            .Where(b => members.Contains(b.RepositoryId) && b.State == SqlBackupState.Available)
            .GroupBy(b => new { b.JobId, b.CopyJobId, b.VmNativeId, b.RepositoryId })
            .Select(g => new
            {
                g.Key.JobId,
                g.Key.CopyJobId,
                g.Key.VmNativeId,
                g.Key.RepositoryId,
                Count = g.Count(),
                Stored = g.Sum(b => b.NewStoredBytes),
                Oldest = g.Min(b => b.CreatedUtc),
                Newest = g.Max(b => b.CreatedUtc),
                Name = g.OrderByDescending(b => b.CreatedUtc).Select(b => b.VmName).First(),
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var deleting = await db.RestorePoints.CountAsync(r => members.Contains(r.RepositoryId) && r.State == RestorePointState.Deleting, cancellationToken).ConfigureAwait(false);
        var jobs = await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);
        var copyJobs = await db.CopyJobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);
        var maintenance = await db.Sessions.AsNoTracking()
            .Where(s => s.Kind == SessionKind.RepositoryMaintenance && s.RepositoryId != null && (s.RepositoryId == id || members.Contains(s.RepositoryId.Value)))
            .OrderByDescending(s => s.CreatedUtc)
            .Select(s => new RepositoryMaintenanceDto(s.Id, s.Name, s.State.ToString(), s.CreatedUtc, s.EndedUtc, s.Summary))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        // The group of a job's data: its copy job first (copies belong to no backup job), then an existing backup job.
        (string Kind, Guid? Job, Guid? Copy) GroupOf(Guid? jobId, Guid? copyJobId) =>
            copyJobId is { } copy ? (RepositoryContentGroupKinds.Copy, null, copy)
            : jobId is { } job && jobs.ContainsKey(job) ? (RepositoryContentGroupKinds.Job, job, null)
            : (RepositoryContentGroupKinds.None, null, null);

        var rows = new Dictionary<(string Kind, Guid? Job, Guid? Copy), Dictionary<(string Id, string? Scope), ObjectRow>>();
        Dictionary<(string Id, string? Scope), ObjectRow> GroupRows((string, Guid?, Guid?) key) =>
            rows.TryGetValue(key, out var found) ? found : rows[key] = [];
        var names = new Dictionary<(string, Guid?, Guid?), (string Name, DateTimeOffset At)>();
        void Name((string, Guid?, Guid?) key, string name, DateTimeOffset at)
        {
            if (!names.TryGetValue(key, out var known) || known.At < at)
            {
                names[key] = (name, at);
            }
        }

        foreach (var p in points)
        {
            var key = GroupOf(p.JobId, p.CopyJobId);
            var objects = GroupRows(key);
            var row = objects.TryGetValue((p.VmNativeId, p.Scope), out var existing) ? existing : objects[(p.VmNativeId, p.Scope)] = new ObjectRow(p.VmNativeId, p.Scope, p.Latest.ObjectKind);
            row.Add(p.Latest.VmName, p.Count, 0, p.Stored, p.Logical, p.Oldest, p.Newest, p.RepositoryId);
            Name(key, p.Latest.JobName, p.Newest);
        }

        foreach (var b in sql)
        {
            // SQL Server backups carry no object kind: they join the object of the same id in their group, else a VM of their own.
            var key = GroupOf(b.JobId, b.CopyJobId);
            var objects = GroupRows(key);
            var row = objects.Values.FirstOrDefault(o => o.Id == b.VmNativeId)
                ?? (objects[(b.VmNativeId, null)] = new ObjectRow(b.VmNativeId, null, RestorePointObjectKinds.Vm));
            row.Add(b.Name, 0, b.Count, b.Stored, 0, b.Oldest, b.Newest, b.RepositoryId);
        }

        var groups = rows.Select(g =>
            {
                var (kind, job, copy) = g.Key;
                var name = kind switch
                {
                    RepositoryContentGroupKinds.Job => jobs[job!.Value],
                    RepositoryContentGroupKinds.Copy => copyJobs.GetValueOrDefault(copy!.Value) ?? names.GetValueOrDefault(g.Key).Name ?? "Removed copy job",
                    _ => "Without job",
                };
                var objects = g.Value.Values.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(o => new RepositoryContentObjectDto(o.Id, o.Scope, o.Name, o.Kind, o.Points, o.SqlBackups, o.Stored, o.Logical, o.Oldest, o.Newest,
                        extents is null ? [] : [.. o.Repositories.Select(r => extents.GetValueOrDefault(r) ?? r.ToString()).Order(StringComparer.OrdinalIgnoreCase)]))
                    .ToList();
                var exists = kind == RepositoryContentGroupKinds.Job || (kind == RepositoryContentGroupKinds.Copy && copyJobs.ContainsKey(copy!.Value));
                return new RepositoryContentGroupDto(kind, job, copy, name, exists, objects.Sum(o => o.RestorePoints), objects.Sum(o => o.SqlBackups),
                    objects.Sum(o => o.StoredBytes), objects.Sum(o => o.LogicalBytes), objects.Min(o => o.OldestUtc), objects.Max(o => o.NewestUtc), objects);
            })
            .OrderBy(g => g.Kind switch { RepositoryContentGroupKinds.Job => 0, RepositoryContentGroupKinds.Copy => 1, _ => 2 })
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var objectCount = groups.SelectMany(g => g.Objects).Select(o => (o.ObjectNativeId, o.Scope)).Distinct().Count();
        return new RepositoryContentsDto(id, repository.Name, groups.Sum(g => g.RestorePoints), objectCount, groups.Sum(g => g.SqlBackups),
            groups.Sum(g => g.StoredBytes), groups.Sum(g => g.LogicalBytes), deleting, maintenance, groups);
    }

    private sealed class ObjectRow(string id, string? scope, string kind)
    {
        private DateTimeOffset _named = DateTimeOffset.MinValue;

        public string Id { get; } = id;

        public string? Scope { get; } = scope;

        public string Kind { get; } = kind;

        public string Name { get; private set; } = id;

        public int Points { get; private set; }

        public int SqlBackups { get; private set; }

        public long Stored { get; private set; }

        public long Logical { get; private set; }

        public DateTimeOffset? Oldest { get; private set; }

        public DateTimeOffset? Newest { get; private set; }

        public HashSet<Guid> Repositories { get; } = [];

        public void Add(string name, int points, int sqlBackups, long stored, long logical, DateTimeOffset oldest, DateTimeOffset newest, Guid repositoryId)
        {
            if (newest > _named)
            {
                (Name, _named) = (name, newest);
            }

            Points += points;
            SqlBackups += sqlBackups;
            Stored += stored;
            Logical += logical;
            Oldest = Oldest is { } o && o < oldest ? o : oldest;
            Newest = Newest is { } n && n > newest ? n : newest;
            Repositories.Add(repositoryId);
        }
    }
}

/// <summary>
/// Deleting whole backups from a repository: the choice (a backup job's, a copy job's or those without a job, optionally
/// one object's), with the SQL Server backups no job keeps any more, what is kept and why, and the start (marked at once,
/// deleted by maintenance sessions).
/// </summary>
internal static class BackupDeletions
{
    public static string? Validate(DeleteBackupsDto request)
    {
        var chosen = (request.JobId is null ? 0 : 1) + (request.CopyJobId is null ? 0 : 1) + (request.WithoutJob ? 1 : 0);
        if (chosen != 1)
        {
            return "Choose the backups of one backup job (jobId), of one copy job (copyJobId) or those without a job (withoutJob).";
        }

        return request.Scope is not null && string.IsNullOrEmpty(request.ObjectNativeId) ? "A scope needs the object it belongs to (objectNativeId)." : null;
    }

    /// <summary>What a deletion takes: restore points (tracked, with their disks), SQL Server backups (tracked), and those kept and why.</summary>
    public sealed record Plan(List<RestorePointEntity> Points, List<SqlBackupEntity> SqlBackups, List<SkippedRestorePointDto> Skipped)
    {
        public long StoredBytes => Points.Sum(p => p.NewStoredBytes) + SqlBackups.Sum(b => b.NewStoredBytes);
    }

    /// <summary>"3 restore point(s)", "3 restore point(s) and 2 SQL Server backup(s)" or "2 SQL Server backup(s)".</summary>
    public static string Describe(int restorePoints, int sqlBackups) =>
        sqlBackups == 0 ? $"{restorePoints} restore point(s)"
        : restorePoints == 0 ? $"{sqlBackups} SQL Server backup(s)"
        : $"{restorePoints} restore point(s) and {sqlBackups} SQL Server backup(s)";

    /// <summary>
    /// The available restore points of the choice, and its SQL Server backups when no job keeps them any more (those
    /// without a job, or of a removed copy job; a job's own follow its SQL retention), and those of them that are kept and why.
    /// </summary>
    public static async Task<Plan> PlanAsync(AppDbContext db, Guid repositoryId, DeleteBackupsDto request, CancellationToken cancellationToken)
    {
        var members = await db.Repositories.Where(r => r.Id == repositoryId || r.ScaleOutId == repositoryId).Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var points = db.RestorePoints.Include(r => r.Disks).Where(r => members.Contains(r.RepositoryId) && r.State == RestorePointState.Available);
        IQueryable<SqlBackupEntity>? sqlBackups = null;
        var available = db.SqlBackups.Where(b => members.Contains(b.RepositoryId) && b.State == SqlBackupState.Available);
        if (request.CopyJobId is { } copyJobId)
        {
            points = points.Where(r => r.CopyJobId == copyJobId);
            if (!await db.CopyJobs.AnyAsync(c => c.Id == copyJobId, cancellationToken).ConfigureAwait(false))
            {
                sqlBackups = available.Where(b => b.CopyJobId == copyJobId);
            }
        }
        else if (request.JobId is { } jobId)
        {
            points = points.Where(r => r.CopyJobId == null && r.JobId == jobId);
        }
        else
        {
            var jobs = db.Jobs.Select(j => j.Id);
            points = points.Where(r => r.CopyJobId == null && (r.JobId == null || !jobs.Contains(r.JobId.Value)));
            sqlBackups = available.Where(b => b.CopyJobId == null && (b.JobId == null || !jobs.Contains(b.JobId.Value)));
        }

        if (!string.IsNullOrEmpty(request.ObjectNativeId))
        {
            var objectId = request.ObjectNativeId;
            points = request.Scope is { } scope
                ? points.Where(r => r.VmNativeId == objectId && r.ObjectKind != RestorePointObjectKinds.Vm && r.PlatformId == scope)
                : points.Where(r => r.VmNativeId == objectId && r.ObjectKind == RestorePointObjectKinds.Vm);

            // SQL Server backups belong to the object of the same id (as in the contents).
            sqlBackups = sqlBackups?.Where(b => b.VmNativeId == objectId);
        }

        var all = await points.OrderBy(r => r.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        var inUse = await InstantRecovery.InstantRecoveryCatalog.RestorePointsInUseAsync(db, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var plan = new Plan(new List<RestorePointEntity>(all.Count), [], []);
        foreach (var point in all)
        {
            var reason = inUse.Contains(point.Id) ? "An instant recovery runs from it; stop or migrate it first."
                : Immutable(point.ImmutableUntilUtc, now);
            if (reason is null)
            {
                plan.Points.Add(point);
            }
            else
            {
                plan.Skipped.Add(new SkippedRestorePointDto(point.Id, point.VmName, point.CreatedUtc, reason));
            }
        }

        foreach (var backup in sqlBackups is null ? [] : await sqlBackups.OrderBy(b => b.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Immutable(backup.ImmutableUntilUtc, now) is { } reason)
            {
                plan.Skipped.Add(new SkippedRestorePointDto(backup.Id, $"{backup.VmName} ({backup.Instance})", backup.CreatedUtc, reason, SqlBackup: true));
            }
            else
            {
                plan.SqlBackups.Add(backup);
            }
        }

        return plan;
    }

    private static string? Immutable(DateTimeOffset? until, DateTimeOffset now) =>
        until is { } at && at > now ? $"Immutable until {at:yyyy-MM-dd HH:mm} UTC (S3 Object Lock of its repository)." : null;

    /// <summary>
    /// Marks them, so they leave the lists at once, then queues a maintenance session per repository or extent that
    /// deletes them (merged into one that is waiting). Marking comes first: a session that started meanwhile must find
    /// them marked, or it would take them for another delete's and leave them. Only what this call marked goes into the
    /// sessions; if queuing fails, the marks no session takes are taken back.
    /// </summary>
    public static async Task<DeleteBackupsStartedDto> StartAsync(AppDbContext db, SessionQueue queue, Plan plan, CancellationToken cancellationToken)
    {
        var points = new List<(Guid Id, Guid RepositoryId)>(plan.Points.Count);
        foreach (var point in plan.Points)
        {
            if (await CatalogDeletes.MarkRestorePointAsync(db, point.Id, cancellationToken).ConfigureAwait(false) is { } repositoryId)
            {
                points.Add((point.Id, repositoryId));
            }
        }

        var sqlBackups = new List<(Guid Id, Guid RepositoryId)>(plan.SqlBackups.Count);
        foreach (var backup in plan.SqlBackups)
        {
            if (await CatalogDeletes.MarkSqlBackupAsync(db, backup.Id, cancellationToken).ConfigureAwait(false) is { } repositoryId)
            {
                sqlBackups.Add((backup.Id, repositoryId));
            }
        }

        var sessions = new List<Guid>();
        var queued = new HashSet<Guid>();
        try
        {
            var repositoryIds = points.Select(p => p.RepositoryId).Concat(sqlBackups.Select(b => b.RepositoryId)).Distinct().ToList();
            var names = await db.Repositories.Where(r => repositoryIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken).ConfigureAwait(false);
            foreach (var repositoryId in repositoryIds)
            {
                List<Guid> pointIds = [.. points.Where(p => p.RepositoryId == repositoryId).Select(p => p.Id)];
                List<Guid> sqlIds = [.. sqlBackups.Where(b => b.RepositoryId == repositoryId).Select(b => b.Id)];
                var request = new MaintenanceRequest(false, 0, pointIds.Count > 0 ? pointIds : null, sqlIds.Count > 0 ? sqlIds : null);
                sessions.Add(await queue.EnqueueMaintenanceAsync(repositoryId, names.GetValueOrDefault(repositoryId) ?? repositoryId.ToString(), "Backups deleted", cancellationToken, request).ConfigureAwait(false));
                queued.Add(repositoryId);
            }
        }
        catch
        {
            // What no session deletes is available again.
            foreach (var (id, _) in points.Where(p => !queued.Contains(p.RepositoryId)))
            {
                await CatalogDeletes.UnmarkRestorePointAsync(db, id, CancellationToken.None).ConfigureAwait(false);
            }

            foreach (var (id, _) in sqlBackups.Where(b => !queued.Contains(b.RepositoryId)))
            {
                await CatalogDeletes.UnmarkSqlBackupAsync(db, id, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        return new DeleteBackupsStartedDto(sessions, points.Count, sqlBackups.Count);
    }
}
