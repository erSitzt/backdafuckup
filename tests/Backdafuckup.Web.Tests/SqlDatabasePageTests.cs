using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;

namespace Backdafuckup.Web.Tests;

/// <summary>The time axis of a database's restore timeline, and the log chain chip of the list.</summary>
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

    [Fact]
    public void A_database_without_log_backups_shows_restore_points_only_instead_of_not_checked_yet()
    {
        var at = new DateTimeOffset(2026, 11, 30, 22, 5, 0, TimeSpan.Zero);
        SqlCatalogDatabaseDto Database(string state, int? points, DateTimeOffset? lastLog = null) =>
            new(Guid.NewGuid(), "vm-1", "sql01", "SQLEXPRESS", "shop", "FULL", null, state, null, lastLog, at, at, at, null) { PointsOnly = points };

        Assert.Equal("restore points only", SqlDatabases.ChainLabel(SqlDatabases.Shown(Database("Unknown", 3))));
        Assert.Contains("times of its restore points", SqlDatabases.ChainText(SqlDatabases.Shown(Database("Unknown", 3))), StringComparison.Ordinal);

        // Log backups, or a chain a run checked: the chain's own state.
        Assert.Equal("not checked yet", SqlDatabases.ChainLabel(SqlDatabases.Shown(Database("Unknown", null))));
        Assert.Equal("not checked yet", SqlDatabases.ChainLabel(SqlDatabases.Shown(Database("Unknown", 2, lastLog: at))));
        Assert.Equal("no log backups", SqlDatabases.ChainLabel(SqlDatabases.Shown(Database("Simple", 2))));
    }
}
