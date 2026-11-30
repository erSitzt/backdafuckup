using Backdafuckup.Server.Api;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Storage;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Home;

/// <summary>
/// A repository's growth from its space history: how much more it holds than a week ago (over fewer days while the history
/// is shorter) and, when it grows, the days until it is full.
/// </summary>
public static class SpaceGrowth
{
    /// <summary>Growth is shown once the history covers at least this many days.</summary>
    public const int MinimumDays = 2;

    public sealed record Sample(DateOnly Day, long TotalBytes, long FreeBytes);

    /// <param name="HistoryDays">Days between the oldest sample and today.</param>
    public sealed record Result(long? GrowthPerWeekBytes, double? DaysLeft, int HistoryDays);

    public static Result Compute(IReadOnlyList<Sample> samples, long totalNow, long freeNow, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var past = samples.Where(s => s.Day < today).OrderBy(s => s.Day).ToList();
        if (past.Count == 0)
        {
            return new Result(null, null, 0);
        }

        var historyDays = today.DayNumber - past[0].Day.DayNumber;
        if (historyDays < MinimumDays)
        {
            return new Result(null, null, historyDays);
        }

        // The sample a week ago, or the oldest one while the history is shorter.
        var reference = past.LastOrDefault(s => s.Day.DayNumber <= today.DayNumber - 7) ?? past[0];
        var days = today.DayNumber - reference.Day.DayNumber;
        var growth = (totalNow - freeNow) - (reference.TotalBytes - reference.FreeBytes);
        var perDay = (double)growth / days;
        var daysLeft = perDay > 0 ? freeNow / perDay : (double?)null;
        return new Result((long)Math.Round(perDay * 7), daysLeft, historyDays);
    }
}

/// <summary>
/// Records the space of every repository and extent once an hour into today's row of <c>repository_space_samples</c> (the
/// last probe of a day stays), and keeps <see cref="KeepDays"/> days.
/// </summary>
public sealed class RepositorySpaceSampler(
    IDbContextFactory<AppDbContext> dbFactory, RepositoryManager repositories, ScaleOut.IVolumeSpace volumes, TimeProvider time, ILogger<RepositorySpaceSampler> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public const int KeepDays = 400;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                try
                {
                    await SampleAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Recording the repositories' space failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task SampleAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var list = await InfrastructureEndpoints.ListRepositoriesAsync(db, repositories, volumes, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var ids = list.Select(r => r.Id).ToList();
        var rows = await db.RepositorySpaceSamples.Where(s => s.Day == today && ids.Contains(s.RepositoryId))
            .ToDictionaryAsync(s => s.RepositoryId, cancellationToken).ConfigureAwait(false);
        foreach (var repository in list.Where(r => r.TotalBytes is > 0 && r.FreeBytes is not null))
        {
            if (!rows.TryGetValue(repository.Id, out var row))
            {
                row = new RepositorySpaceSampleEntity { RepositoryId = repository.Id, Day = today };
                db.RepositorySpaceSamples.Add(row);
            }

            row.TotalBytes = repository.TotalBytes!.Value;
            row.FreeBytes = repository.FreeBytes!.Value;
            row.SampledUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var cutoff = today.AddDays(-KeepDays);
        await db.RepositorySpaceSamples.Where(s => s.Day < cutoff).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}
