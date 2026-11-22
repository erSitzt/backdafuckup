using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Server.Tests;

/// <summary>A session's throughput chart: its counters sampled while it runs, and the rates the API makes of them.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_running_sessions_counters_are_sampled_every_ten_seconds_and_give_its_throughput()
    {
        var client = await SignedInClientAsync();
        var dbFactory = _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var start = new DateTimeOffset(2026, 11, 22, 21, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var session = new SessionEntity { Kind = SessionKind.Backup, Name = "Nightly", TriggeredBy = "schedule", State = SessionState.Running, CreatedUtc = start, StartedUtc = start };
        var task = new SessionTaskEntity { ObjectNativeId = "vm-1", ObjectName = "app01", State = SessionState.Running, StartedUtc = start };
        session.Tasks.Add(task);
        await using (var db = await dbFactory.CreateDbContextAsync(Ct))
        {
            db.Sessions.Add(session);
            await db.SaveChangesAsync(Ct);
        }

        const long Mb = 1L << 20;
        var tracker = new SessionTracker(dbFactory, new NullLiveNotifier(), clock);
        async Task ProgressAsync(SessionTracker by, int second, long readMb, long storedMb)
        {
            clock.SetUtcNow(start.AddSeconds(second));
            await by.UpdateTaskAsync(task.Id, t => t.Metrics = new TransferMetricsDto { ProcessedBytes = readMb * 2 * Mb, ReadBytes = readMb * Mb, StoredBytes = storedMb * Mb, Seconds = second }, Ct);
            await by.RollUpAsync(session.Id, Ct);
        }

        async Task<int[]> SampledAsync()
        {
            await using var db = await dbFactory.CreateDbContextAsync(Ct);
            return await db.SessionSamples.Where(s => s.SessionId == session.Id).OrderBy(s => s.Second).Select(s => s.Second).ToArrayAsync(Ct);
        }

        // Progress every 2 s gives a sample every 10 s; the first one at once.
        foreach (var second in new[] { 2, 4, 6, 8, 10, 12, 14, 20, 22 })
        {
            await ProgressAsync(tracker, second, second * 100, second * 40);
        }

        Assert.Equal(new[] { 2, 12, 22 }, await SampledAsync());

        // Roll-ups of VMs running in parallel race for the next sample: one of them writes it.
        clock.SetUtcNow(start.AddSeconds(32));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => tracker.RollUpAsync(session.Id, Ct)));
        Assert.Equal(new[] { 2, 12, 22, 32 }, await SampledAsync());

        // After a server restart the samples written before it count.
        var restarted = new SessionTracker(dbFactory, new NullLiveNotifier(), clock);
        await ProgressAsync(restarted, 36, 3600, 1440);
        Assert.Equal(new[] { 2, 12, 22, 32 }, await SampledAsync());

        // 90 s without progress (the next VM's snapshot), then the rest; the session ends at 140 s.
        await ProgressAsync(restarted, 126, 4000, 1600);
        await ProgressAsync(restarted, 136, 5000, 2000);
        clock.SetUtcNow(start.AddSeconds(140));
        await restarted.UpdateTaskAsync(task.Id, t => t.Metrics = t.Metrics! with { ProcessedBytes = 10400 * Mb, ReadBytes = 5200 * Mb, StoredBytes = 2080 * Mb, Seconds = 140 }, Ct);
        await restarted.RollUpAsync(session.Id, Ct);
        await restarted.UpdateSessionAsync(session.Id, s => { s.State = SessionState.Succeeded; s.EndedUtc = start.AddSeconds(140); }, Ct);
        await restarted.RollUpAsync(session.Id, Ct);
        Assert.Equal(new[] { 2, 12, 22, 32, 126, 136 }, await SampledAsync());

        var chart = await Read<SessionThroughputDto>(client.GetAsync($"/api/sessions/{session.Id}/throughput", Ct));
        Assert.Equal(start, chart.StartedUtc);
        Assert.Equal(140, chart.Seconds);
        Assert.Equal(SessionTracker.SampleSeconds, chart.BucketSeconds);

        // 100 MB/s read and 40 MB/s stored while it moved data; the sample at 32 s saw no progress since 22 s (0); the quiet gap
        // flat at its average from 42 s on; the end from the session's final count, in the bucket of the sample at 136 s.
        Assert.Equal([2, 12, 22, 32, 42, 126, 140], chart.Points.Select(p => p.Second));
        Assert.Equal(100.0 * Mb, chart.Points[1].Read);
        Assert.Equal(40.0 * Mb, chart.Points[1].Stored);
        Assert.Equal(200.0 * Mb, chart.Points[1].Processed);
        Assert.Equal(0, chart.Points[3].Read);
        Assert.Equal(chart.Points[4].Read, chart.Points[5].Read);
        Assert.Equal((4000 - 2200) * Mb / 94.0, chart.Points[5].Read, 3);
        Assert.Equal((5200 - 4000) * Mb / 14.0, chart.Points[^1].Read, 3);
    }

    [Fact]
    public void A_long_session_gets_wider_buckets_and_a_counter_that_starts_over_gives_no_negative_rate()
    {
        // Nine hours of samples every 10 s: buckets of 220 s keep the chart at most 150 points.
        var samples = Enumerable.Range(1, 9 * 360).Select(i => new SessionSampleEntity { Second = i * 10, ReadBytes = i * 1000L, StoredBytes = i * 100L, ProcessedBytes = i * 2000L }).ToList();
        var (bucket, points) = SessionThroughput.Compute(samples, 9 * 3600);
        Assert.Equal(220, bucket);
        Assert.True(points.Count <= SessionThroughput.MaxPoints, $"{points.Count} points");
        Assert.All(points, p => Assert.Equal(100, p.Read, 3));

        // A VM's transfer started over: its counter went down, the rate is 0 there and right again after.
        var (_, restarted) = SessionThroughput.Compute([new() { Second = 10, ReadBytes = 5000 }, new() { Second = 20, ReadBytes = 1000 }, new() { Second = 30, ReadBytes = 3000 }], 30);
        Assert.Equal([500.0, 0, 200], restarted.Select(p => p.Read));
    }
}
