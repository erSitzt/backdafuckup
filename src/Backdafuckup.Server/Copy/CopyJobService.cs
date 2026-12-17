using System.Globalization;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.ScaleOut;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Copy;

/// <summary>A copy job request the server refuses, with the HTTP status to answer.</summary>
public sealed class CopyJobRequestException(string message, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>Backup copy jobs: list, create, change, delete.</summary>
public sealed class CopyJobService(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    public async Task<IReadOnlyList<CopyJobDto>> JobsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var jobs = await db.CopyJobs.AsNoTracking().OrderBy(j => j.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        var sources = await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);
        var repositories = await db.Repositories.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken).ConfigureAwait(false);
        var running = (await db.Sessions
            .Where(s => s.Kind == SessionKind.Copy && s.CopyJobId != null && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping))
            .Select(s => s.CopyJobId!.Value).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var copies = await db.RestorePoints.Where(r => r.CopyJobId != null && r.State == RestorePointState.Available)
            .GroupBy(r => r.CopyJobId!.Value).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken).ConfigureAwait(false);
        var last = await Api.JobRuns.LastCopyRunsAsync(db, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var result = new List<CopyJobDto>();
        foreach (var job in jobs)
        {
            var (pending, since) = await CopySelection.PendingAsync(db, job, await RepositoryGroups.MembersAsync(db, job.TargetRepositoryId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            var next = job.Enabled && job.Mode == CopyJobMode.Scheduled && job.Schedule.Kind != ScheduleKind.None ? job.NextRunUtc ?? ScheduleCalculator.Next(job.Schedule, now) : null;
            result.Add(new CopyJobDto(
                job.Id, job.Name, job.Description, job.Enabled, job.SourceJobIds, [.. job.SourceJobIds.Select(s => sources.GetValueOrDefault(s) ?? "(removed)")],
                job.TargetRepositoryId, repositories.GetValueOrDefault(job.TargetRepositoryId) ?? "?", job.Mode.ToString(), job.IncludeSqlBackups, job.Schedule.ToDto(),
                job.Window is { } w ? new CopyWindowDto(w.Days, w.Start, w.End, w.TimeZoneId) : null, job.MaxMBps,
                job.RetentionPoints, job.RetentionWeekly, job.RetentionMonthly, job.RetentionYearly,
                job.LastRunUtc, job.LastResult?.ToString(), next, running.Contains(job.Id), pending, since, copies.GetValueOrDefault(job.Id), last.TryGetValue(job.Id, out var session) ? session : null));
        }

        return result;
    }

    public async Task<CopyJobDto> SaveAsync(Guid? id, CopyJobRequestDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 100)
        {
            throw new CopyJobRequestException("The name must have 1 to 100 characters.");
        }

        if (!Enum.TryParse<CopyJobMode>(request.Mode, true, out var mode) || !Enum.IsDefined(mode))
        {
            throw new CopyJobRequestException($"Unknown mode '{request.Mode}': Immediate or Scheduled.");
        }

        var schedule = request.Schedule?.FromDto() ?? new JobSchedule();
        if (mode == CopyJobMode.Scheduled && schedule.Kind == ScheduleKind.None)
        {
            throw new CopyJobRequestException("A scheduled copy job needs a daily or weekly schedule.");
        }

        if (request.SourceJobIds is not { Count: > 0 })
        {
            throw new CopyJobRequestException("Choose at least one backup job whose restore points are copied.");
        }

        if (request.RetentionPoints is < 1 or > 10_000 || request.RetentionWeekly is < 0 or > 520 || request.RetentionMonthly is < 0 or > 240 || request.RetentionYearly is < 0 or > 100)
        {
            throw new CopyJobRequestException("Keep between 1 and 10000 restore points, and 0 to 520 weekly, 0 to 240 monthly and 0 to 100 yearly ones.");
        }

        if (request.MaxMBps is < 1 or > 100_000)
        {
            throw new CopyJobRequestException("The bandwidth limit is between 1 and 100000 MB/s, or none.");
        }

        var window = request.Window is { } w ? Window(w) : null;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var sourceIds = request.SourceJobIds.Distinct().ToList();
        var sources = await db.Jobs.AsNoTracking().Where(j => sourceIds.Contains(j.Id)).Select(j => new { j.Id, j.Name, j.RepositoryId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (sources.Count != sourceIds.Count)
        {
            throw new CopyJobRequestException("A source job does not exist.");
        }

        var target = await db.Repositories.AsNoTracking().FirstOrDefaultAsync(r => r.Id == request.TargetRepositoryId, cancellationToken).ConfigureAwait(false)
            ?? throw new CopyJobRequestException($"Repository {request.TargetRepositoryId} does not exist.");
        if (target.ScaleOutId is not null)
        {
            throw new CopyJobRequestException($"{target.Name} is an extent of a scale-out repository: choose the scale-out repository.");
        }

        // The copies go elsewhere than the backups, in chunks of the same size (a copy keeps the chunks it copies).
        var logical = await RepositoryGroups.LogicalAsync(db, cancellationToken).ConfigureAwait(false);
        foreach (var source in sources.Where(s => logical.GetValueOrDefault(s.RepositoryId, s.RepositoryId) == target.Id))
        {
            throw new CopyJobRequestException($"Backup job {source.Name} writes into {target.Name} itself: copies need another repository.");
        }

        var sizes = await ChunkSizesAsync(db, [target.Id, .. sources.Select(s => logical.GetValueOrDefault(s.RepositoryId, s.RepositoryId))], cancellationToken).ConfigureAwait(false);
        if (sizes.Select(s => s.ChunkSize).Distinct().Count() > 1)
        {
            throw new CopyJobRequestException(
                $"The repositories have different chunk sizes ({string.Join(", ", sizes.Select(s => $"{s.Name} {s.ChunkSize / 1024} KiB"))}); a copy keeps its chunks, so the target needs the sources' chunk size.");
        }

        if (await db.CopyJobs.AnyAsync(j => j.Name == name && j.Id != id, cancellationToken).ConfigureAwait(false))
        {
            throw new CopyJobRequestException($"A copy job named '{name}' exists already.", StatusCodes.Status409Conflict);
        }

        var job = id is { } existing
            ? await db.CopyJobs.FirstOrDefaultAsync(j => j.Id == existing, cancellationToken).ConfigureAwait(false) ?? throw new CopyJobRequestException($"Copy job {existing} does not exist.", StatusCodes.Status404NotFound)
            : db.CopyJobs.Add(new CopyJobEntity { Name = name, CreatedUtc = time.GetUtcNow() }).Entity;
        if (id is not null && job.TargetRepositoryId != request.TargetRepositoryId
            && await db.RestorePoints.AnyAsync(r => r.CopyJobId == job.Id && r.State == RestorePointState.Available, cancellationToken).ConfigureAwait(false))
        {
            throw new CopyJobRequestException("The job has copies in its repository: they stay there with its retention. Create a new copy job for another target.", StatusCodes.Status409Conflict);
        }

        job.Name = name;
        job.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        job.Enabled = request.Enabled;
        job.SourceJobIds = sourceIds;
        job.TargetRepositoryId = target.Id;
        job.Mode = mode;
        job.IncludeSqlBackups = request.IncludeSqlBackups;
        job.Schedule = schedule;
        job.Window = window;
        job.MaxMBps = request.MaxMBps;
        job.RetentionPoints = request.RetentionPoints;
        job.RetentionWeekly = request.RetentionWeekly;
        job.RetentionMonthly = request.RetentionMonthly;
        job.RetentionYearly = request.RetentionYearly;
        job.NextRunUtc = null; // the scheduler computes it from the (new) schedule
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (await JobsAsync(cancellationToken).ConfigureAwait(false)).First(j => j.Id == job.Id);
    }

    /// <summary>Deletes the job; its copies stay (as restore points of no job) until they are deleted.</summary>
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Sessions.AnyAsync(s => s.Kind == SessionKind.Copy && s.CopyJobId == id && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping), cancellationToken).ConfigureAwait(false))
        {
            throw new CopyJobRequestException("The copy job is queued or running: stop it first.", StatusCodes.Status409Conflict);
        }

        if (await db.CopyJobs.Where(j => j.Id == id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            throw new CopyJobRequestException($"Copy job {id} does not exist.", StatusCodes.Status404NotFound);
        }
    }

    private static ScaleOutWindow Window(CopyWindowDto window)
    {
        if (window.Days is not { Count: > 0 })
        {
            throw new CopyJobRequestException("A copy window needs at least one day.");
        }

        foreach (var time in new[] { window.Start, window.End })
        {
            if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                throw new CopyJobRequestException($"'{time}' is no time of day (HH:mm).");
            }
        }

        if (window.Start == window.End)
        {
            throw new CopyJobRequestException("A copy window needs different start and end times.");
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(window.TimeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new CopyJobRequestException($"Unknown time zone '{window.TimeZoneId}'.");
        }

        return new ScaleOutWindow { Days = [.. window.Days.Distinct()], Start = window.Start, End = window.End, TimeZoneId = window.TimeZoneId };
    }

    /// <summary>The chunk size of each repository, a scale-out's as its extents' (each listed).</summary>
    private static async Task<List<(string Name, int ChunkSize)>> ChunkSizesAsync(AppDbContext db, IReadOnlyList<Guid> repositoryIds, CancellationToken cancellationToken)
    {
        var ids = repositoryIds.Distinct().ToList();
        var rows = await db.Repositories.AsNoTracking().Where(r => ids.Contains(r.Id) || (r.ScaleOutId != null && ids.Contains(r.ScaleOutId.Value)))
            .Select(r => new { r.Name, r.ChunkSize, r.Kind }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Where(r => r.Kind != RepositoryKind.ScaleOut && r.ChunkSize > 0).Select(r => (r.Name, r.ChunkSize))];
    }
}
