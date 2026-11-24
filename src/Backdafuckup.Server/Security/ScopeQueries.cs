using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>Catalog lookups for a user's scope (spec 2026-11-23-1344, F5).</summary>
public static class ScopeQueries
{
    /// <summary>
    /// The connections (pools, vCenters, the computers' one) that hold a VM or computer of the user's groups, by the stored
    /// inventory and by restore points (a VM gone from the inventory); null with a global role (all of them).
    /// </summary>
    public static async Task<HashSet<Guid>?> ConnectionsAsync(AppDbContext db, UserScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ReadsAll)
        {
            return null;
        }

        var visible = scope.Visible.ToList();
        var ids = await db.Inventory.AsNoTracking().Where(i => i.Kind == Core.Hypervisor.InventoryKind.Vm && visible.Contains(i.NativeId)).Select(i => i.ConnectionId)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        ids.AddRange(await db.RestorePoints.AsNoTracking().Where(r => r.ConnectionId != null && visible.Contains(r.VmNativeId)).Select(r => r.ConnectionId!.Value)
            .Distinct().ToListAsync(ct).ConfigureAwait(false));

        // A computer of the groups: the computers' built-in connection.
        if (await db.Computers.AsNoTracking().AnyAsync(c => visible.Contains(c.NativeId), ct).ConfigureAwait(false))
        {
            ids.AddRange(await db.Connections.AsNoTracking().Where(c => c.Kind == Core.Hypervisor.HypervisorKind.Computers).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false));
        }

        return [.. ids];
    }

    /// <summary>
    /// Why the user may not <paramref name="action"/> the instant recovery of the session, or null: Restore operator, or a
    /// role on a group of Restore operator for its own instant recoveries and for those whose VMs are all in its groups.
    /// </summary>
    public static async Task<string?> InstantRecoveryRefusalAsync(AppDbContext db, UserScope scope, Guid sessionId, string? me, string action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.Unlimited(UserRoles.RestoreOperator))
        {
            return null;
        }

        var by = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.TriggeredBy).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (scope.HasScoped(UserRoles.RestoreOperator) && string.Equals(by, me, StringComparison.Ordinal))
        {
            return null;
        }

        var pointIds = await db.InstantRecoveryVms.AsNoTracking().Where(v => v.SessionId == sessionId).Select(v => v.RestorePointId).ToListAsync(ct).ConfigureAwait(false);
        var vms = await db.RestorePoints.AsNoTracking().Where(p => pointIds.Contains(p.Id)).Select(p => p.VmNativeId).ToListAsync(ct).ConfigureAwait(false);
        return vms.Count == pointIds.Count && scope.AllowsAll(UserRoles.RestoreOperator, vms) ? null : scope.Refusal(UserRoles.RestoreOperator, $"{action} this instant recovery");
    }

    /// <summary>The VM or computer an agent runs in, as object groups name it (its VM's native id, or the computer's).</summary>
    public static async Task<string?> AgentObjectAsync(AppDbContext db, AgentEntity agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.ComputerId is { } computer)
        {
            return await db.Computers.AsNoTracking().Where(c => c.Id == computer).Select(c => c.NativeId).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? agent.VmNativeId;
        }

        return agent.VmNativeId;
    }
}
