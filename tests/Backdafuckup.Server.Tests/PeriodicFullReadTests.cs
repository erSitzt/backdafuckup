using Backdafuckup.Server.Engine;

namespace Backdafuckup.Server.Tests;

/// <summary>When a folder backup reads every file (spec 2026-12-04-1144-folder-change-detection).</summary>
public sealed class PeriodicFullReadTests
{
    private static readonly DateTimeOffset Last = new(2026, 11, 27, 21, 0, 30, TimeSpan.Zero);

    [Fact]
    public void A_tree_is_read_in_full_when_its_last_full_read_is_the_interval_old_also_a_little_earlier_in_the_day()
    {
        Assert.Null(PeriodicFullRead.Due(Last, 7, Last.AddDays(6)));
        Assert.Null(PeriodicFullRead.Due(Last, 7, Last.AddDays(7) - TimeSpan.FromHours(3)));

        var due = PeriodicFullRead.Due(Last, 7, Last.AddDays(7) - TimeSpan.FromMinutes(5));
        Assert.NotNull(due);
        Assert.StartsWith("the periodic full read every 7 days, last 2026-11-2", due, StringComparison.Ordinal);
        Assert.NotNull(PeriodicFullRead.Due(Last, 1, Last.AddDays(1)));
        Assert.Contains("every day", PeriodicFullRead.Due(Last, 1, Last.AddDays(1)), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_last_full_read_is_due_and_0_days_turns_the_full_read_off()
    {
        Assert.Contains("no run that read every file of this volume is recorded", PeriodicFullRead.Due(null, 7, Last), StringComparison.Ordinal);
        Assert.Null(PeriodicFullRead.Due(null, 0, Last));
        Assert.Null(PeriodicFullRead.Due(Last, 0, Last.AddYears(1)));
    }
}
