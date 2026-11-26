using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;

namespace Backdafuckup.Server.Sql;

/// <summary>
/// Which SQL Server backups of a VM its point-in-time window needs, for a backup job's own backups and for a copy job's
/// copies alike. The window starts at the oldest of the newest N restore points (weekly, monthly and yearly points do
/// not stretch it; they keep only the snapshot fulls inside them), or without restore points at the newest native full.
/// Kept are native and system fulls from the window's start (plus the newest one of each instance before it), and log
/// backups from the oldest kept base.
/// </summary>
public static class SqlRetentionWindow
{
    public static DateTimeOffset? Start(IEnumerable<DateTimeOffset> pointTimes, int points, IEnumerable<SqlBackupEntity> backups) =>
        RetentionPlanner.CountWindowStart(pointTimes, points)
        ?? backups.Where(b => b.Kind == SqlBackupKind.Full).Select(b => (DateTimeOffset?)b.CreatedUtc).Max();

    public static HashSet<Guid> Keep(IEnumerable<SqlBackupEntity> backups, DateTimeOffset window)
    {
        var ordered = backups.OrderBy(b => b.CreatedUtc).ToList();
        var keep = new HashSet<Guid>();
        foreach (var kind in new[] { SqlBackupKind.Full, SqlBackupKind.SystemFull })
        {
            var ofKind = ordered.Where(b => b.Kind == kind).ToList();
            keep.UnionWith(ofKind.Where(b => b.CreatedUtc >= window).Select(b => b.Id));
            foreach (var instance in ofKind.Select(b => b.Instance).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (ofKind.LastOrDefault(b => string.Equals(b.Instance, instance, StringComparison.OrdinalIgnoreCase) && b.CreatedUtc < window) is { } before)
                {
                    keep.Add(before.Id);
                }
            }
        }

        var oldestBase = ordered.Where(b => b.Kind == SqlBackupKind.Full && keep.Contains(b.Id)).Select(b => (DateTimeOffset?)b.CreatedUtc).Min();
        var logsFrom = oldestBase is { } full && full < window ? full : window;
        keep.UnionWith(ordered.Where(b => b.Kind == SqlBackupKind.Log && b.CreatedUtc >= logsFrom).Select(b => b.Id));
        return keep;
    }
}
