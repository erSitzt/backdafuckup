using System.Security.Claims;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>
/// What a user's roles reach (spec 2026-11-23-1344, F5): the global role holds on everything; Read-only, Restore operator
/// and Operator on an object group hold on the group's VMs and computers only. A VM's role is the higher of the global
/// one and the best scoped one of a group that holds it. Members for a single SQL instance count for SQL publishing only.
/// </summary>
public sealed class UserScope
{
    private readonly Dictionary<string, int> _ranks;

    internal UserScope(string? global, Dictionary<string, int> ranks, IReadOnlyList<(string Role, string Group)> assignments)
    {
        Global = global;
        _ranks = ranks;
        Assignments = assignments;
    }

    /// <summary>The global role, or null.</summary>
    public string? Global { get; }

    public int GlobalRank => UserRoles.Rank(Global);

    /// <summary>The user's standard roles on object groups (role, group name), for messages.</summary>
    public IReadOnlyList<(string Role, string Group)> Assignments { get; }

    /// <summary>A global role: the user sees everything that role sees.</summary>
    public bool ReadsAll => GlobalRank >= 0;

    /// <summary>The VMs and computers (native ids) the user sees through roles on groups; empty with none.</summary>
    public IReadOnlyCollection<string> Visible => _ranks.Keys;

    /// <summary>Whether the global role is at least <paramref name="minimum"/>, so no object needs checking.</summary>
    public bool Unlimited(string minimum) => GlobalRank >= UserRoles.Rank(minimum);

    /// <summary>Whether some role on a group is at least <paramref name="minimum"/> (the endpoint may let the user in and check the object).</summary>
    public bool HasScoped(string minimum) => Assignments.Any(a => UserRoles.Rank(a.Role) >= UserRoles.Rank(minimum));

    /// <summary>The user's role on the object: the global one, or the best of the groups that hold it; -1 for none.</summary>
    public int RankOn(string? nativeId) =>
        Math.Max(GlobalRank, nativeId is not null && _ranks.TryGetValue(nativeId, out var rank) ? rank : -1);

    public bool Allows(string minimum, string? nativeId) => RankOn(nativeId) >= UserRoles.Rank(minimum);

    public bool Sees(string? nativeId) => Allows(UserRoles.ReadOnly, nativeId);

    /// <summary>Whether every object is allowed (and there is at least one, unless the global role allows everything).</summary>
    public bool AllowsAll(string minimum, IEnumerable<string> nativeIds)
    {
        if (Unlimited(minimum))
        {
            return true;
        }

        var ids = nativeIds.ToList();
        return ids.Count > 0 && ids.All(id => Allows(minimum, id));
    }

    /// <summary>Why the user may not <paramref name="action"/> (e.g. "restore dev-web01"), for a 403.</summary>
    public string Refusal(string minimum, string action)
    {
        var mine = Assignments.Where(a => UserRoles.Rank(a.Role) >= UserRoles.Rank(minimum)).ToList();
        var role = UserRoles.Display(minimum);
        if (mine.Count == 0)
        {
            return $"To {action} needs the role {role}; yours is {UserRoles.Display(Global)}"
                   + (Assignments.Count == 0 ? "." : $", with {string.Join(", ", Assignments.Select(a => $"{UserRoles.Display(a.Role)} on {a.Group}"))}.");
        }

        var groups = mine.Select(a => a.Group).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return $"Your role {role} on the group{(groups.Count == 1 ? string.Empty : "s")} {string.Join(", ", groups)} does not reach this: to {action} needs it on a group that holds every object involved.";
    }
}

/// <summary>Builds a user's <see cref="UserScope"/> from the role assignments and the groups' objects (cached by the resolver).</summary>
public sealed class ObjectScope(IDbContextFactory<AppDbContext> dbFactory, ObjectGroupResolver resolver)
{
    private const string ItemKey = "bdfu.scope";

    /// <summary>The roles of groups that give standard rights on the group's objects (SQL publisher is handled by <see cref="SqlPublishScope"/>).</summary>
    public static readonly string[] StandardRoles = [UserRoles.ReadOnly, UserRoles.RestoreOperator, UserRoles.Operator];

    /// <summary>The scope of the request's user, built once per request.</summary>
    public async Task<UserScope> ForAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(ItemKey, out var cached) && cached is UserScope scope)
        {
            return scope;
        }

        scope = await ForAsync(context.User, context.RequestAborted).ConfigureAwait(false);
        context.Items[ItemKey] = scope;
        return scope;
    }

    public Task<UserScope> ForAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return ForAsync(AppRoles.Of(user), ScopedRoles.UserId(user), cancellationToken);
    }

    /// <summary>The scope of a user by id, with the global role given (a session's start checks its user again this way).</summary>
    public async Task<UserScope> ForAsync(string? global, Guid? userId, CancellationToken cancellationToken)
    {
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var assignments = new List<(string Role, string Group)>();

        // A global Operator or Administrator has every right a group could add.
        if (userId is not { } id || UserRoles.Rank(global) >= UserRoles.Rank(UserRoles.Operator))
        {
            return new UserScope(global, ranks, assignments);
        }

        List<(string Role, ObjectGroupEntity Group)> groups;
        List<VmReplacementEntity> replacements;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var rows = await db.ScopedRoleAssignments.AsNoTracking().Where(a => a.UserId == id && StandardRoles.Contains(a.Role))
                .Select(a => new { a.Role, a.GroupId }).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return new UserScope(global, ranks, assignments);
            }

            var ids = rows.Select(r => r.GroupId).Distinct().ToList();
            var entities = await db.ObjectGroups.AsNoTracking().Include(g => g.Members).Include(g => g.Rules).Where(g => ids.Contains(g.Id))
                .ToDictionaryAsync(g => g.Id, cancellationToken).ConfigureAwait(false);
            groups = [.. rows.Where(r => entities.ContainsKey(r.GroupId)).Select(r => (r.Role, entities[r.GroupId])).OrderBy(r => r.Item2.Name, StringComparer.OrdinalIgnoreCase)];
            replacements = await db.VmReplacements.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var (role, group) in groups)
        {
            assignments.Add((role, group.Name));
            var members = SqlPublishScope.Members(group).Where(m => m.Instance is null).ToList();
            var preview = await resolver.ResolveAsync(members, SqlPublishScope.Rules(group), refresh: false, cancellationToken).ConfigureAwait(false);
            var rank = UserRoles.Rank(role);
            foreach (var obj in preview.Objects.Where(o => o.Instance is null))
            {
                Raise(obj.NativeId, rank);
            }
        }

        // A VM restored over its original gets a new id: it stays in the groups of the one it replaced.
        var successors = replacements.GroupBy(r => r.ReplacedVmId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(r => r.VmId).ToList(), StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(ranks.Keys);
        while (queue.TryDequeue(out var replaced))
        {
            foreach (var vm in successors.GetValueOrDefault(replaced) ?? [])
            {
                if (Raise(vm, ranks[replaced]))
                {
                    queue.Enqueue(vm);
                }
            }
        }

        return new UserScope(global, ranks, assignments);

        bool Raise(string nativeId, int rank)
        {
            if (ranks.TryGetValue(nativeId, out var current) && current >= rank)
            {
                return false;
            }

            ranks[nativeId] = rank;
            return true;
        }
    }
}

public static class ObjectScopeExtensions
{
    /// <summary>The request user's scope (see <see cref="ObjectScope"/>).</summary>
    public static Task<UserScope> ScopeAsync(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.RequestServices.GetRequiredService<ObjectScope>().ForAsync(context);
    }

    /// <summary>A 403 with the reason, in the shape the console shows.</summary>
    public static IResult Forbidden(string detail) => Results.Problem(detail, statusCode: StatusCodes.Status403Forbidden);
}

/// <summary>The checks of restore points against a user's scope, shared by the endpoints.</summary>
public static class ScopeChecks
{
    /// <summary>
    /// Why the user may not <paramref name="action"/> (e.g. "restore dev-web01") with the restore point at
    /// <paramref name="minimum"/>, or null. Roles on object groups reach VMs and computers of the groups, not Kubernetes.
    /// </summary>
    public static string? PointRefusal(this UserScope scope, RestorePointEntity point, string minimum, string action)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(point);
        if (scope.Unlimited(minimum))
        {
            return null;
        }

        if (point.ObjectKind is not (RestorePointObjectKinds.Vm or RestorePointObjectKinds.Computer))
        {
            return $"Roles on object groups reach VMs and computers; {point.VmName} is Kubernetes: to {action} needs the role {UserRoles.Display(minimum)} for everything.";
        }

        return scope.Allows(minimum, point.VmNativeId) ? null : scope.Refusal(minimum, action);
    }

    /// <summary>
    /// Why the user may not restore the whole VM (or computer) of the point into <paramref name="targetConnectionId"/>, or
    /// null: with a role on a group, a VM of the group goes back over itself or as a new VM into its own pool or vCenter.
    /// </summary>
    public static string? RestoreRefusal(this UserScope scope, RestorePointEntity point, Guid? targetConnectionId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(point);
        if (scope.Unlimited(UserRoles.RestoreOperator))
        {
            return null;
        }

        if (scope.PointRefusal(point, UserRoles.RestoreOperator, $"restore {point.VmName}") is { } refusal)
        {
            return refusal;
        }

        if (point.ObjectKind == RestorePointObjectKinds.Computer)
        {
            return $"{point.VmName} is a computer: as a VM it goes into a pool or vCenter of your choice, which needs the role {UserRoles.Display(UserRoles.RestoreOperator)} for everything. Its files come back through File-level restore.";
        }

        return targetConnectionId is { } target && target != point.ConnectionId
            ? $"With a role on an object group, {point.VmName} is restored into the pool or vCenter it was backed up from only (over itself or as a new VM)."
            : null;
    }
}
