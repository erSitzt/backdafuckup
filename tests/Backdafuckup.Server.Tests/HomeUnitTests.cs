using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Home;
using Backdafuckup.Server.ScaleOut;

namespace Backdafuckup.Server.Tests;

/// <summary>The home screen's arithmetic: space growth and days left, schedule occurrences and medians, rebalance windows.</summary>
public sealed class HomeUnitTests
{
    private static readonly DateOnly Today = new(2026, 11, 22);

    [Fact]
    public void Growth_needs_two_days_of_history_and_uses_the_sample_a_week_ago()
    {
        const long Gb = 1L << 30;
        Assert.Equal(new SpaceGrowth.Result(null, null, 0), SpaceGrowth.Compute([], 100 * Gb, 40 * Gb, Today));
        Assert.Equal(new SpaceGrowth.Result(null, null, 1), SpaceGrowth.Compute([new(Today.AddDays(-1), 100 * Gb, 41 * Gb)], 100 * Gb, 40 * Gb, Today));

        // Two days: 2 GB more in two days, 7 GB a week, 40 days left.
        var two = SpaceGrowth.Compute([new(Today.AddDays(-2), 100 * Gb, 42 * Gb)], 100 * Gb, 40 * Gb, Today);
        Assert.Equal(7 * Gb, two.GrowthPerWeekBytes);
        Assert.Equal(40, two.DaysLeft);
        Assert.Equal(2, two.HistoryDays);

        // A longer history: the sample a week ago counts, older and newer ones do not.
        var samples = new SpaceGrowth.Sample[] { new(Today.AddDays(-30), 100 * Gb, 90 * Gb), new(Today.AddDays(-7), 100 * Gb, 54 * Gb), new(Today.AddDays(-1), 100 * Gb, 40 * Gb) };
        var week = SpaceGrowth.Compute(samples, 100 * Gb, 40 * Gb, Today);
        Assert.Equal(14 * Gb, week.GrowthPerWeekBytes);
        Assert.Equal(20, week.DaysLeft);
        Assert.Equal(30, week.HistoryDays);

        // Shrinking: no days left; today's own sample is ignored.
        var shrinking = SpaceGrowth.Compute([new(Today.AddDays(-7), 100 * Gb, 30 * Gb), new(Today, 100 * Gb, 1 * Gb)], 100 * Gb, 40 * Gb, Today);
        Assert.True(shrinking.GrowthPerWeekBytes < 0);
        Assert.Null(shrinking.DaysLeft);
    }

    [Fact]
    public void A_schedule_gives_its_occurrences_in_a_span_also_across_a_daylight_saving_change()
    {
        var weekdays = new JobSchedule { Kind = ScheduleKind.Weekly, TimeOfDay = new TimeOnly(22, 0), DaysOfWeek = (1 << (int)DayOfWeek.Saturday) | (1 << (int)DayOfWeek.Sunday), TimeZoneId = "Europe/Berlin" };
        var from = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero); // Friday; the clocks go back on Sunday the 25th
        var occurrences = ScheduleOutlook.Occurrences(weekdays, from, from.AddDays(7)).ToList();
        Assert.Equal([new DateTimeOffset(2026, 10, 24, 20, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 25, 21, 0, 0, TimeSpan.Zero)], occurrences);
        Assert.Empty(ScheduleOutlook.Occurrences(new JobSchedule { Kind = ScheduleKind.None }, from, from.AddDays(7)));
    }

    [Fact]
    public void The_estimate_is_the_median_of_the_runs()
    {
        Assert.Null(ScheduleOutlook.Median([]));
        Assert.Equal(TimeSpan.FromMinutes(20), ScheduleOutlook.Median([TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20)]));
        Assert.Equal(TimeSpan.FromMinutes(15), ScheduleOutlook.Median([TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20)]));
    }

    [Fact]
    public void A_rebalance_window_is_the_running_one_or_the_next()
    {
        var window = new ScaleOutWindow { Days = [DayOfWeek.Saturday], Start = "22:00", End = "06:00", TimeZoneId = "UTC" };
        var saturday = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal((saturday.AddHours(10), saturday.AddHours(18)), ScaleOutWindows.CurrentOrNext(window, saturday));

        // Inside it (Sunday 02:00, the window that began on Saturday) and after it (the next Saturday).
        Assert.Equal((saturday.AddHours(10), saturday.AddHours(18)), ScaleOutWindows.CurrentOrNext(window, saturday.AddHours(14)));
        Assert.Equal((saturday.AddDays(7).AddHours(10), saturday.AddDays(7).AddHours(18)), ScaleOutWindows.CurrentOrNext(window, saturday.AddHours(19)));
        Assert.Null(ScaleOutWindows.CurrentOrNext(new ScaleOutWindow { Days = [] }, saturday));
    }
}
