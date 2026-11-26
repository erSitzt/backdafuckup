using System.Globalization;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// How many restore points of one object (VM, computer, namespace) a job keeps: the newest <see cref="Points"/>, and
/// besides them the newest point of each of the most recent <see cref="Weekly"/> calendar weeks, <see cref="Monthly"/>
/// months and <see cref="Yearly"/> years that have one (GFS).
/// </summary>
public sealed record RetentionPolicy(int Points, int Weekly = 0, int Monthly = 0, int Yearly = 0)
{
    public bool HasLongTerm => Weekly > 0 || Monthly > 0 || Yearly > 0;
}

/// <summary>Why a restore point is kept (a point can be kept for several reasons).</summary>
[Flags]
public enum RetentionReason
{
    None = 0,
    Recent = 1,
    Weekly = 2,
    Monthly = 4,
    Yearly = 8,
}

/// <summary>
/// Decides which restore points a <see cref="RetentionPolicy"/> keeps. Weeks are ISO 8601 weeks (they start on Monday),
/// months and years calendar ones, all in the job's time zone; the current week, month and year count. A period without
/// a restore point is not counted, so a missed week does not cost a weekly point.
/// </summary>
public static class RetentionPlanner
{
    /// <summary>The points to keep and why; points not in the result are deleted. <paramref name="points"/> are one object's.</summary>
    public static Dictionary<T, RetentionReason> Keep<T>(IEnumerable<T> points, Func<T, DateTimeOffset> created, RetentionPolicy policy, TimeZoneInfo zone)
        where T : notnull
    {
        var newestFirst = points.OrderByDescending(created).ToList();
        var keep = new Dictionary<T, RetentionReason>();
        foreach (var point in newestFirst.Take(Math.Max(1, policy.Points)))
        {
            keep[point] = RetentionReason.Recent;
        }

        Mark(newestFirst, created, zone, policy.Weekly, RetentionReason.Weekly, local => (ISOWeek.GetYear(local), ISOWeek.GetWeekOfYear(local)), keep);
        Mark(newestFirst, created, zone, policy.Monthly, RetentionReason.Monthly, local => (local.Year, local.Month), keep);
        Mark(newestFirst, created, zone, policy.Yearly, RetentionReason.Yearly, local => (local.Year, 0), keep);
        return keep;
    }

    /// <summary>
    /// When the newest <paramref name="points"/> restore points begin (the oldest of them): the start of the window that
    /// point-in-time restores (SQL Server logs) cover. Weekly, monthly and yearly points do not stretch it.
    /// </summary>
    public static DateTimeOffset? CountWindowStart(IEnumerable<DateTimeOffset> created, int points) =>
        created.OrderByDescending(c => c).Take(Math.Max(1, points)).Select(c => (DateTimeOffset?)c).LastOrDefault();

    /// <summary>A short text for logs and the console, e.g. "14 restore points, 4 weekly, 12 monthly, 2 yearly".</summary>
    public static string Describe(RetentionPolicy policy)
    {
        var parts = new List<string> { $"{Math.Max(1, policy.Points)} restore point(s)" };
        if (policy.Weekly > 0)
        {
            parts.Add($"{policy.Weekly} weekly");
        }

        if (policy.Monthly > 0)
        {
            parts.Add($"{policy.Monthly} monthly");
        }

        if (policy.Yearly > 0)
        {
            parts.Add($"{policy.Yearly} yearly");
        }

        return string.Join(", ", parts);
    }

    private static void Mark<T>(
        List<T> newestFirst, Func<T, DateTimeOffset> created, TimeZoneInfo zone, int count, RetentionReason reason, Func<DateTime, (int, int)> period, Dictionary<T, RetentionReason> keep)
        where T : notnull
    {
        if (count <= 0)
        {
            return;
        }

        var seen = new HashSet<(int, int)>();
        foreach (var point in newestFirst)
        {
            // The first point met of a period is its newest one.
            if (seen.Add(period(TimeZoneInfo.ConvertTime(created(point), zone).DateTime)))
            {
                keep[point] = keep.GetValueOrDefault(point) | reason;
                if (seen.Count == count)
                {
                    return;
                }
            }
        }
    }
}
