using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>
/// The sessions a user without a global role sees (spec 2026-11-23-1344, F5): the ones it started, and with a role on an
/// object group the ones of the groups' VMs and computers: backups and SQL backups of jobs that hold one, sessions with a
/// task for one (restores, publishes, file restores; once they run), and instant recoveries of their restore points.
/// </summary>
internal static class SessionScope
{
    public static async Task<IQueryable<SessionEntity>> VisibleAsync(AppDbContext db, UserScope scope, string? me, CancellationToken ct)
    {
        var query = db.Sessions.AsQueryable();
        if (scope.ReadsAll)
        {
            return query;
        }

        var visible = scope.Visible.ToList();
        if (visible.Count == 0)
        {
            return query.Where(s => s.TriggeredBy == me);
        }

        var jobIds = await db.JobObjects.AsNoTracking().Where(o => visible.Contains(o.NativeId)).Select(o => o.JobId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var recoveries = await db.InstantRecoveryVms.AsNoTracking()
            .Where(v => db.RestorePoints.Any(p => p.Id == v.RestorePointId && visible.Contains(p.VmNativeId)))
            .Select(v => v.SessionId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return query.Where(s => s.TriggeredBy == me || (s.JobId != null && jobIds.Contains(s.JobId.Value)) || recoveries.Contains(s.Id)
                                || s.Tasks.Any(t => visible.Contains(t.ObjectNativeId)));
    }

    public static async Task<bool> SeesAsync(AppDbContext db, UserScope scope, string? me, Guid sessionId, CancellationToken ct) =>
        scope.ReadsAll || await (await VisibleAsync(db, scope, me, ct).ConfigureAwait(false)).AnyAsync(s => s.Id == sessionId, ct).ConfigureAwait(false);

    /// <summary>Whether the session's tasks and log lines are trimmed to the user's VMs: a session of several teams' VMs it did not start.</summary>
    public static bool Trims(UserScope scope, SessionEntity session, string? me) =>
        !scope.ReadsAll && !string.Equals(session.TriggeredBy, me, StringComparison.Ordinal);
}
