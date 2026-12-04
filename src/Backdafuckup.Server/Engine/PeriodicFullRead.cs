namespace Backdafuckup.Server.Engine;

/// <summary>
/// The periodic full read of folder backups (spec 2026-12-04-1144-folder-change-detection): every so many days a run reads
/// every file instead of taking unchanged ones over, so what no comparison sees (content written with the times set back, a
/// stamp that missed a change) is in the restore points again at the latest then. Its chunks still deduplicate.
/// </summary>
public static class PeriodicFullRead
{
    /// <summary>A run a little earlier in the day than the one that read every file still counts as the day it is due.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromHours(2);

    /// <summary>
    /// Why a tree whose files were last all read at <paramref name="lastUtc"/> (null: not recorded) is read in full now, or
    /// null if it is not due (or <paramref name="days"/> is 0: never).
    /// </summary>
    public static string? Due(DateTimeOffset? lastUtc, int days, DateTimeOffset nowUtc)
    {
        if (days <= 0)
        {
            return null;
        }

        var every = days == 1 ? "every day" : $"every {days} days";
        if (lastUtc is not { } last)
        {
            return $"the periodic full read {every}; no run that read every file of this volume is recorded";
        }

        return nowUtc - last >= TimeSpan.FromDays(days) - Slack
            ? $"the periodic full read {every}, last {last.ToLocalTime():yyyy-MM-dd HH:mm}"
            : null;
    }
}
