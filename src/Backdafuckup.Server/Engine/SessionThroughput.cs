using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;

namespace Backdafuckup.Server.Engine;

/// <summary>A session's throughput chart from the counters sampled while it ran (<see cref="SessionTracker.SampleSeconds"/>).</summary>
public static class SessionThroughput
{
    /// <summary>The chart has at most about this many points; a longer session gets wider buckets.</summary>
    public const int MaxPoints = 150;

    /// <summary>
    /// The rates per bucket: the last sample in each bucket against the one before (the start, with nothing moved, first).
    /// A gap without samples (nothing reported progress) is drawn flat at its average, not as a slope from the point before.
    /// </summary>
    public static (int BucketSeconds, List<ThroughputPointDto> Points) Compute(IEnumerable<SessionSampleEntity> samples, double seconds)
    {
        var step = SessionTracker.SampleSeconds;
        var bucket = Math.Max(step, (int)Math.Ceiling(seconds / MaxPoints / step) * step);
        var points = new List<ThroughputPointDto>();
        var previous = new SessionSampleEntity();
        foreach (var sample in samples.OrderBy(s => s.Second).GroupBy(s => (s.Second + bucket - 1) / bucket).Select(g => g.Last()))
        {
            var span = sample.Second - previous.Second;
            if (span <= 0)
            {
                continue;
            }

            var point = new ThroughputPointDto(
                sample.Second,
                Rate(sample.ProcessedBytes - previous.ProcessedBytes, span),
                Rate(sample.ReadBytes - previous.ReadBytes, span),
                Rate(sample.StoredBytes - previous.StoredBytes, span));
            if (span > 2 * bucket)
            {
                points.Add(point with { Second = previous.Second + bucket });
            }

            points.Add(point);
            previous = sample;
        }

        return (bucket, points);
    }

    /// <summary>A counter that went down (a VM's transfer started over) gives no rate, not a negative one.</summary>
    private static double Rate(long bytes, int seconds) => Math.Max(0, bytes) / (double)seconds;
}
