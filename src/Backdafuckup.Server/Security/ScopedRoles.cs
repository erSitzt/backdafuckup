using System.Security.Claims;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>
/// An endpoint that a global role of at least <see cref="MinimumGlobal"/> may use, or a user with <see cref="Role"/> on an
/// object group (spec 2026-11-23-1344). The endpoint then checks the object: a scoped role holds on its groups only.
/// </summary>
public sealed record ScopedRoleRequirement(string Role, string MinimumGlobal) : IAuthorizationRequirement;

/// <summary>Grants <see cref="ScopedRoleRequirement"/>: the global role, else a scoped assignment of the role in the catalog.</summary>
public sealed class ScopedRoleHandler(IDbContextFactory<AppDbContext> dbFactory) : AuthorizationHandler<ScopedRoleRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopedRoleRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);
        if (context.User.Identity?.IsAuthenticated != true || context.User.IsMetricsToken())
        {
            return;
        }

        if (AppRoles.Rank(AppRoles.Of(context.User)) >= AppRoles.Rank(requirement.MinimumGlobal))
        {
            context.Succeed(requirement);
            return;
        }

        if (ScopedRoles.UserId(context.User) is { } id)
        {
            await using var db = await dbFactory.CreateDbContextAsync().ConfigureAwait(false);
            if (await db.ScopedRoleAssignments.AnyAsync(a => a.UserId == id && a.Role == requirement.Role).ConfigureAwait(false))
            {
                context.Succeed(requirement);
            }
        }
    }
}

public static class ScopedRoles
{
    public static Guid? UserId(ClaimsPrincipal user) =>
        Guid.TryParse(user?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    /// <summary>The roles the user has on object groups.</summary>
    public static async Task<List<string>> OfAsync(AppDbContext db, Guid userId, CancellationToken cancellationToken) =>
        await db.ScopedRoleAssignments.AsNoTracking().Where(a => a.UserId == userId).Select(a => a.Role).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
}

/// <summary>
/// Where a user may publish SQL Server databases (and stage exports): everywhere with a global role of Restore operator or
/// above; with the SQL publisher role only onto the instances of its groups. Checked by the endpoints and again by the
/// session when it starts (a group may have changed in between).
/// </summary>
public sealed class SqlPublishScope(IDbContextFactory<AppDbContext> dbFactory, ObjectGroupResolver resolver)
{
    /// <summary>Whether the user reads everything (a global role); without one, a SQL publisher sees the SQL area and its own sessions only.</summary>
    public static bool ReadsAll(ClaimsPrincipal user) => AppRoles.Rank(AppRoles.Of(user)) >= AppRoles.Rank(AppRoles.ReadOnly);

    /// <summary>The VMs and computers the user may publish onto (all of them, or the ones of a group with any or one instance); null for every one.</summary>
    public async Task<HashSet<string>?> AllowedVmsAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var targets = await TargetsAsync(user, cancellationToken).ConfigureAwait(false);
        return targets.All
            ? null
            : targets.VmNativeIds.Concat(targets.Instances.Select(i => i[..i.LastIndexOf('/')])).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether the user's global role allows every target, so no group is checked.</summary>
    public static bool Unlimited(ClaimsPrincipal user) => AppRoles.Rank(AppRoles.Of(user)) >= AppRoles.Rank(AppRoles.RestoreOperator);

    public async Task<SqlPublishTargetsDto> TargetsAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (Unlimited(user))
        {
            return new SqlPublishTargetsDto(true, [], [], []);
        }

        var groups = await GroupsAsync(ScopedRoles.UserId(user), cancellationToken).ConfigureAwait(false);
        var vms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var instances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var preview = await resolver.ResolveAsync(Members(group), Rules(group), refresh: false, cancellationToken).ConfigureAwait(false);
            foreach (var obj in preview.Objects)
            {
                if (obj.Instance is { } instance)
                {
                    instances.Add($"{obj.NativeId}/{instance}");
                }
                else
                {
                    vms.Add(obj.NativeId);
                }
            }
        }

        return new SqlPublishTargetsDto(false, [.. vms.Order(StringComparer.OrdinalIgnoreCase)], [.. instances.Order(StringComparer.OrdinalIgnoreCase)], [.. groups.Select(g => g.Name)]);
    }

    /// <summary>Why the user may not publish onto the instance (on the VM or computer), or null. Without an instance: why not onto any of the VM.</summary>
    public Task<string?> RefusalAsync(ClaimsPrincipal user, string vmNativeId, string? instance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Unlimited(user) ? Task.FromResult<string?>(null) : RefusalAsync(ScopedRoles.UserId(user), vmNativeId, instance, cancellationToken);
    }

    /// <summary>The check of a session at its start, for the user that started it (by name; a user no longer there is not checked again).</summary>
    public async Task<string?> RefusalAsync(string? userName, string vmNativeId, string? instance, CancellationToken cancellationToken)
    {
        Guid userId;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.IsNullOrEmpty(userName) || await db.Users.AsNoTracking().Where(u => u.UserName == userName).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is not { } id)
            {
                return null;
            }

            var roles = await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId == id select r.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (AppRoles.Rank(UserRoles.Highest(roles.OfType<string>())) >= AppRoles.Rank(AppRoles.RestoreOperator))
            {
                return null;
            }

            userId = id;
        }

        return await RefusalAsync(userId, vmNativeId, instance, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> RefusalAsync(Guid? userId, string vmNativeId, string? instance, CancellationToken cancellationToken)
    {
        var groups = await GroupsAsync(userId, cancellationToken).ConfigureAwait(false);
        foreach (var group in groups)
        {
            if (await resolver.ContainsAsync(group.Id, vmNativeId, instance, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
        }

        var (objects, _) = await resolver.ObjectsAsync(rescan: false, cancellationToken).ConfigureAwait(false);
        var name = objects.FirstOrDefault(o => string.Equals(o.NativeId, vmNativeId, StringComparison.OrdinalIgnoreCase))?.Name ?? vmNativeId;
        var what = instance is null ? name : $"{name}, instance {instance}";
        return groups.Count == 0
            ? $"Your role {AppRoles.Display(UserRoles.SqlPublisher)} has no object group: an administrator gives it one under Users & Roles."
            : $"Your role {AppRoles.Display(UserRoles.SqlPublisher)} allows publishing to the instances of the group{(groups.Count == 1 ? string.Empty : "s")} {string.Join(", ", groups.Select(g => g.Name))}; {what} is in none of them.";
    }

    private async Task<List<ObjectGroupEntity>> GroupsAsync(Guid? userId, CancellationToken cancellationToken)
    {
        if (userId is not { } id)
        {
            return [];
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var groupIds = await db.ScopedRoleAssignments.AsNoTracking().Where(a => a.UserId == id && a.Role == UserRoles.SqlPublisher).Select(a => a.GroupId).ToListAsync(cancellationToken).ConfigureAwait(false);
        return await db.ObjectGroups.AsNoTracking().Include(g => g.Members).Include(g => g.Rules).Where(g => groupIds.Contains(g.Id)).OrderBy(g => g.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static List<ObjectGroupMemberDto> Members(ObjectGroupEntity group) => [.. group.Members.Select(m => new ObjectGroupMemberDto(m.NativeId, m.Instance, m.Name))];

    internal static List<ObjectGroupRuleDto> Rules(ObjectGroupEntity group) => [.. group.Rules.Select(r => new ObjectGroupRuleDto(r.Kind, r.Value))];
}
