using Backdafuckup.Server.Engine;

namespace Backdafuckup.Server.Tests;

[Trait("Category", "Unit")]
public sealed class RetentionPlannerTests
{
    private static readonly TimeZoneInfo Berlin = ScheduleCalculator.FindZone("Europe/Berlin");

    private static List<DateTimeOffset> Kept(IEnumerable<DateTimeOffset> points, RetentionPolicy policy, TimeZoneInfo? zone = null) =>
        [.. RetentionPlanner.Keep(points, p => p, policy, zone ?? TimeZoneInfo.Utc).Keys.OrderBy(p => p)];

    private static IEnumerable<DateTimeOffset> Daily(DateTimeOffset first, int days) => Enumerable.Range(0, days).Select(d => first.AddDays(d));

    [Fact]
    public void Without_weekly_monthly_or_yearly_points_it_keeps_the_newest_n_and_at_least_one()
    {
        var points = Daily(new DateTimeOffset(2026, 11, 1, 22, 0, 0, TimeSpan.Zero), 20).ToList();

        Assert.Equal(points[^14..], Kept(points, new RetentionPolicy(14)));
        Assert.Equal([points[^1]], Kept(points, new RetentionPolicy(0)));
        Assert.Equal(points, Kept(points, new RetentionPolicy(100)));
    }

    [Fact]
    public void Weekly_points_are_the_newest_of_each_recent_week_from_monday()
    {
        // Daily at 22:00 UTC from Monday 2026-09-07 to Wednesday 2026-11-18.
        var points = Daily(new DateTimeOffset(2026, 9, 7, 22, 0, 0, TimeSpan.Zero), 73).ToList();
        var keep = RetentionPlanner.Keep(points, p => p, new RetentionPolicy(7, Weekly: 4), TimeZoneInfo.Utc);

        var weekly = keep.Where(k => k.Value.HasFlag(RetentionReason.Weekly)).Select(k => k.Key).OrderBy(p => p).ToList();
        Assert.Equal(
            [new(2026, 11, 1, 22, 0, 0, TimeSpan.Zero), new(2026, 11, 8, 22, 0, 0, TimeSpan.Zero), new(2026, 11, 15, 22, 0, 0, TimeSpan.Zero), new(2026, 11, 18, 22, 0, 0, TimeSpan.Zero)],
            weekly);

        // The newest 7 (Thursday 2026-11-12 to Wednesday 2026-11-18) plus the older Sundays 11-01 and 11-08.
        Assert.Equal(9, keep.Count);
        Assert.Equal(RetentionReason.Recent | RetentionReason.Weekly, keep[new DateTimeOffset(2026, 11, 18, 22, 0, 0, TimeSpan.Zero)]);
        Assert.Equal(RetentionReason.Recent | RetentionReason.Weekly, keep[new DateTimeOffset(2026, 11, 15, 22, 0, 0, TimeSpan.Zero)]);
        Assert.Equal(RetentionReason.Weekly, keep[new DateTimeOffset(2026, 11, 1, 22, 0, 0, TimeSpan.Zero)]);
    }

    [Fact]
    public void A_week_without_a_restore_point_does_not_cost_a_weekly_point()
    {
        // Weeks 41, 42 and 44 of 2026 have points (Wednesdays), week 43 has none.
        DateTimeOffset[] points =
        [
            new(2026, 10, 7, 22, 0, 0, TimeSpan.Zero), new(2026, 10, 14, 22, 0, 0, TimeSpan.Zero), new(2026, 10, 28, 22, 0, 0, TimeSpan.Zero),
        ];

        Assert.Equal(points, Kept(points, new RetentionPolicy(1, Weekly: 3)));
    }

    [Fact]
    public void Periods_are_counted_in_the_jobs_time_zone()
    {
        // Sunday 2026-11-08 23:30 in Berlin is 22:30 UTC; Monday 00:30 in Berlin is still Sunday 23:30 UTC.
        var sunday = new DateTimeOffset(2026, 11, 8, 22, 30, 0, TimeSpan.Zero);
        var monday = new DateTimeOffset(2026, 11, 8, 23, 30, 0, TimeSpan.Zero);
        var earlierSunday = new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset[] points = [earlierSunday, sunday, monday];

        // In Berlin the two are in different weeks; in UTC all three are in Sunday's week, whose newest is Monday 00:30 Berlin.
        Assert.Equal([sunday, monday], Kept(points, new RetentionPolicy(1, Weekly: 2), Berlin));
        Assert.Equal([monday], Kept(points, new RetentionPolicy(1, Weekly: 2), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Month_ends_follow_the_time_zone_across_the_daylight_saving_change()
    {
        // After the change on 2026-10-25 Berlin is UTC+1: 2026-10-31 23:30 Berlin is 22:30 UTC, 2026-11-01 00:30 Berlin is 23:30 UTC on October 31.
        var october = new DateTimeOffset(2026, 10, 31, 22, 30, 0, TimeSpan.Zero);
        var november = new DateTimeOffset(2026, 10, 31, 23, 30, 0, TimeSpan.Zero);
        var midOctober = new DateTimeOffset(2026, 10, 15, 22, 0, 0, TimeSpan.Zero);
        DateTimeOffset[] points = [midOctober, october, november];

        Assert.Equal([october, november], Kept(points, new RetentionPolicy(1, Monthly: 2), Berlin));
        Assert.Equal([november], Kept(points, new RetentionPolicy(1, Monthly: 2), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Iso_week_53_spans_the_new_year_while_years_split_at_january_first()
    {
        // 2026 has 53 ISO weeks: Tuesday 2026-12-29 and Saturday 2027-01-02 are both in 2026-W53.
        var tuesday = new DateTimeOffset(2026, 12, 29, 22, 0, 0, TimeSpan.Zero);
        var newYearsEve = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var saturday = new DateTimeOffset(2027, 1, 2, 22, 0, 0, TimeSpan.Zero);
        var weekBefore = new DateTimeOffset(2026, 12, 22, 22, 0, 0, TimeSpan.Zero);
        DateTimeOffset[] points = [weekBefore, tuesday, newYearsEve, saturday];

        Assert.Equal([weekBefore, saturday], Kept(points, new RetentionPolicy(1, Weekly: 2)));
        Assert.Equal([newYearsEve, saturday], Kept(points, new RetentionPolicy(1, Yearly: 2)));
        Assert.Equal([newYearsEve, saturday], Kept(points, new RetentionPolicy(1, Monthly: 5)));
    }

    [Fact]
    public void A_point_kept_for_several_reasons_is_counted_once()
    {
        var points = Daily(new DateTimeOffset(2025, 1, 1, 22, 0, 0, TimeSpan.Zero), 700).ToList();
        var keep = RetentionPlanner.Keep(points, p => p, new RetentionPolicy(14, Weekly: 8, Monthly: 12, Yearly: 3), TimeZoneInfo.Utc);

        var newest = points[^1];
        Assert.Equal(RetentionReason.Recent | RetentionReason.Weekly | RetentionReason.Monthly | RetentionReason.Yearly, keep[newest]);
        Assert.Equal(12, keep.Count(k => k.Value.HasFlag(RetentionReason.Monthly)));
        Assert.Equal(2, keep.Count(k => k.Value.HasFlag(RetentionReason.Yearly))); // only 2025 and 2026 have points
        Assert.Equal(new DateTimeOffset(2025, 12, 31, 22, 0, 0, TimeSpan.Zero), keep.Where(k => k.Value.HasFlag(RetentionReason.Yearly)).Min(k => k.Key));
    }

    [Fact]
    public void The_point_in_time_window_starts_at_the_oldest_of_the_newest_n_points()
    {
        var points = Daily(new DateTimeOffset(2026, 11, 1, 22, 0, 0, TimeSpan.Zero), 20).ToList();

        Assert.Equal(points[^14], RetentionPlanner.CountWindowStart(points, 14));
        Assert.Equal(points[0], RetentionPlanner.CountWindowStart(points, 100));
        Assert.Equal(points[^1], RetentionPlanner.CountWindowStart(points, 0));
        Assert.Null(RetentionPlanner.CountWindowStart([], 14));
    }

    [Fact]
    public void It_describes_the_policy_in_words()
    {
        Assert.Equal("14 restore point(s)", RetentionPlanner.Describe(new RetentionPolicy(14)));
        Assert.Equal("7 restore point(s), 4 weekly, 12 monthly, 2 yearly", RetentionPlanner.Describe(new RetentionPolicy(7, 4, 12, 2)));
    }
}
