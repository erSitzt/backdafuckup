using Backdafuckup.Web.Pages;

namespace Backdafuckup.Web.Tests;

/// <summary>The time axis of a database's restore timeline.</summary>
public sealed class SqlDatabasePageTests
{
    [Fact]
    public void Ticks_of_a_range_over_a_day_name_the_date_at_midnight_and_the_time_otherwise()
    {
        var midnight = new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 24)));
        var fortnight = TimeSpan.FromDays(14);

        Assert.Equal("Nov 24", SqlDatabase.TickLabel(midnight, fortnight));
        Assert.Equal("12:00", SqlDatabase.TickLabel(midnight.AddHours(12), fortnight));

        // Within a day every tick is an hour, midnight included.
        Assert.Equal("00:00", SqlDatabase.TickLabel(midnight, TimeSpan.FromHours(20)));
    }
}
