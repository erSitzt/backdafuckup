using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>
/// Object groups and the roles users have on them (spec 2026-11-23-1344, F1 and F3), for administrators. A group is in
/// use while a user has a role on it and cannot be deleted then. Changing a user's scoped roles renews their security
/// stamp, like a change of the global role.
/// </summary>
public static class ObjectGroupEndpoints
{
    public static void MapObjectGroupEndpoints(this IEndpointRouteBuilder app)
    {
        var groups = app.MapGroup("/api/object-groups");
        groups.MapGet("/", async (AppDbContext db, ObjectGroupResolver resolver, OidcSettingsStore oidc, AdSettingsStore directory, CancellationToken ct) =>
        {
            var list = await db.ObjectGroups.AsNoTracking().Include(g => g.Members).Include(g => g.Rules).OrderBy(g => g.Name).ToListAsync(ct);
            var usedBy = await UsedByAsync(db, oidc, directory, ct);
            var result = new List<ObjectGroupDto>();
            foreach (var group in list)
            {
                var preview = await resolver.ResolveAsync(SqlPublishScope.Members(group), SqlPublishScope.Rules(group), refresh: false, ct);
                result.Add(ToDto(group, preview.Objects.Select(o => o.NativeId).Distinct(StringComparer.OrdinalIgnoreCase).Count(), usedBy.GetValueOrDefault(group.Id) ?? []));
            }

            return Results.Ok(result);
        }).WithDescription("The object groups with their members, rules, how many VMs and computers are in each now, and who has a role on them.");

        groups.MapGet("/{id:guid}/objects", async (Guid id, AppDbContext db, ObjectGroupResolver resolver, CancellationToken ct) =>
            await db.ObjectGroups.AsNoTracking().Include(g => g.Members).Include(g => g.Rules).FirstOrDefaultAsync(g => g.Id == id, ct) is { } group
                ? Results.Ok(await resolver.ResolveAsync(SqlPublishScope.Members(group), SqlPublishScope.Rules(group), refresh: false, ct))
                : NotFound(id)).WithDescription("The VMs, computers and SQL instances in a group now, each with why (chosen by hand or which rule).");

        groups.MapGet("/candidates", async (ObjectGroupResolver resolver, CancellationToken ct) =>
        {
            var (objects, _) = await resolver.ObjectsAsync(rescan: false, ct);
            return Results.Ok(objects.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .Select(o => new GroupObjectDto(o.Kind, o.NativeId, o.Name, o.ConnectionName, o.Kind == "computer" ? "computer" : o.FolderPath ?? string.Join(", ", o.Tags))).ToList());
        }).WithDescription("Every VM and computer that can be chosen as a member (the stored inventory and the computers).");

        groups.MapPost("/preview", async (SaveObjectGroupDto request, ObjectGroupResolver resolver, CancellationToken ct) =>
            Validate(request) is { } problem
                ? problem
                : Results.Ok(await resolver.ResolveAsync(request.Members ?? [], request.Rules ?? [], refresh: true, ct)))
            .WithDescription("What a group with these members and rules would hold now (the inventory read again), before it is saved.");

        groups.MapPost("/", async (SaveObjectGroupDto request, AppDbContext db, TimeProvider time, HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (Validate(request) is { } problem)
            {
                return problem;
            }

            var name = request.Name.Trim();
            if (await db.ObjectGroups.AnyAsync(g => g.Name == name, ct))
            {
                return Results.Problem($"There is a group {name} already.", statusCode: StatusCodes.Status409Conflict);
            }

            var group = new ObjectGroupEntity { Name = name, CreatedUtc = time.GetUtcNow(), UpdatedUtc = time.GetUtcNow() };
            Apply(group, request);
            db.ObjectGroups.Add(group);
            await db.SaveChangesAsync(ct);
            Log(logs, http, $"created object group {name} ({group.Members.Count} members, {group.Rules.Count} rules)");
            return Results.Ok(ToDto(group, 0, []));
        }).WithDescription("Creates an object group: VMs, computers and SQL instances chosen by hand, and rules that match the inventory.");

        groups.MapPut("/{id:guid}", async (Guid id, SaveObjectGroupDto request, AppDbContext db, OidcSettingsStore oidc, AdSettingsStore directory, TimeProvider time, HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (Validate(request) is { } problem)
            {
                return problem;
            }

            if (await db.ObjectGroups.Include(g => g.Members).Include(g => g.Rules).FirstOrDefaultAsync(g => g.Id == id, ct) is not { } group)
            {
                return NotFound(id);
            }

            var name = request.Name.Trim();
            if (await db.ObjectGroups.AnyAsync(g => g.Name == name && g.Id != id, ct))
            {
                return Results.Problem($"There is a group {name} already.", statusCode: StatusCodes.Status409Conflict);
            }

            db.RemoveRange(group.Members);
            db.RemoveRange(group.Rules);
            group.Members.Clear();
            group.Rules.Clear();
            group.Name = name;
            group.UpdatedUtc = time.GetUtcNow();
            Apply(group, request);
            await db.SaveChangesAsync(ct);
            Log(logs, http, $"changed object group {name} ({group.Members.Count} members, {group.Rules.Count} rules)");
            return Results.Ok(ToDto(group, 0, (await UsedByAsync(db, oidc, directory, ct)).GetValueOrDefault(id) ?? []));
        }).WithDescription("Changes a group's name, description, members and rules; roles on it then hold on what it holds now.");

        groups.MapDelete("/{id:guid}", async (Guid id, AppDbContext db, OidcSettingsStore oidc, AdSettingsStore directory, HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (await db.ObjectGroups.FirstOrDefaultAsync(g => g.Id == id, ct) is not { } group)
            {
                return NotFound(id);
            }

            if ((await UsedByAsync(db, oidc, directory, ct)).GetValueOrDefault(id) is { Count: > 0 } users)
            {
                return Results.Problem($"{group.Name} is in use: {string.Join(", ", users)}. Take these roles away first (and the identity provider's values and directory groups on it).", statusCode: StatusCodes.Status409Conflict);
            }

            db.ObjectGroups.Remove(group);
            await db.SaveChangesAsync(ct);
            Log(logs, http, $"deleted object group {group.Name}");
            return Results.NoContent();
        }).WithDescription("Deletes a group that no user has a role on.");

        app.MapPut("/api/users/{id:guid}/scoped-roles", async (
            Guid id, List<ScopedRoleDto> request, UserManager<AppUser> manager, AppDbContext db, TimeProvider time, HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (await manager.FindByIdAsync(id.ToString()) is not { } user)
            {
                return Results.Problem($"There is no user {id}.", statusCode: StatusCodes.Status404NotFound);
            }

            var wanted = (request ?? []).DistinctBy(r => (r.Role, r.GroupId)).ToList();
            if (wanted.FirstOrDefault(r => !UserRoles.Scoped.Contains(r.Role)) is { } wrong)
            {
                return Results.Problem($"'{wrong.Role}' cannot be given on a group; one of {string.Join(", ", UserRoles.Scoped)}.", statusCode: StatusCodes.Status400BadRequest);
            }

            var groupIds = wanted.Select(r => r.GroupId).ToList();
            var known = await db.ObjectGroups.Where(g => groupIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Name, ct);
            if (wanted.FirstOrDefault(r => !known.ContainsKey(r.GroupId)) is { } missing)
            {
                return Results.Problem($"There is no object group {missing.GroupId}.", statusCode: StatusCodes.Status400BadRequest);
            }

            // Only the roles an administrator gave; the ones from the identity provider follow its claim at each sign-in.
            var fromProvider = await db.ScopedRoleAssignments.Where(a => a.UserId == id && a.Source != ScopedRoleSources.Manual).Select(a => new { a.Role, a.GroupId }).ToListAsync(ct);
            wanted = [.. wanted.Where(r => (r.Source ?? ScopedRoleSources.Manual) == ScopedRoleSources.Manual && !fromProvider.Any(p => p.Role == r.Role && p.GroupId == r.GroupId))];
            await db.ScopedRoleAssignments.Where(a => a.UserId == id && a.Source == ScopedRoleSources.Manual).ExecuteDeleteAsync(ct);
            db.ScopedRoleAssignments.AddRange(wanted.Select(r => new ScopedRoleAssignmentEntity { UserId = id, Role = r.Role, GroupId = r.GroupId, CreatedUtc = time.GetUtcNow() }));
            await db.SaveChangesAsync(ct);
            await manager.UpdateSecurityStampAsync(user);
            var text = wanted.Count == 0 ? "none" : string.Join(", ", wanted.Select(r => $"{UserRoles.Display(r.Role)} on {known[r.GroupId]}"));
            Log(logs, http, $"set the scoped roles of {user.UserName}: {text}");
            return Results.Ok(wanted.Select(r => r with { GroupName = known[r.GroupId], Source = ScopedRoleSources.Manual }).ToList());
        }).WithDescription("Sets the roles on object groups an administrator gives a user (SQL publisher on dev-sql), replacing the ones given before; roles from the identity provider stay.");
    }

    /// <summary>Per group, who has a role on it ("dev1: SQL publisher") and which identity provider values give one.</summary>
    internal static async Task<Dictionary<Guid, List<string>>> UsedByAsync(AppDbContext db, OidcSettingsStore oidc, AdSettingsStore directory, CancellationToken ct)
    {
        var users = (await (from a in db.ScopedRoleAssignments join u in db.Users on a.UserId equals u.Id select new { a.GroupId, u.UserName, a.Role }).ToListAsync(ct))
            .Select(x => (x.GroupId, Text: $"{x.UserName}: {UserRoles.Display(x.Role)}"));
        var values = oidc.Current.ScopedValues.Select(v => (v.GroupId, Text: $"{oidc.Current.DisplayName} value {v.Value}: {UserRoles.Display(v.Role)}"));
        var directoryGroups = directory.Current.ScopedGroups.Select(v => (v.GroupId, Text: $"directory group {v.Value}: {UserRoles.Display(v.Role)}"));
        return users.Concat(values).Concat(directoryGroups).GroupBy(x => x.GroupId).ToDictionary(g => g.Key, g => g.Select(x => x.Text).Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static IResult? Validate(SaveObjectGroupDto request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 100)
        {
            return Results.Problem("A group needs a name of up to 100 characters.", statusCode: StatusCodes.Status400BadRequest);
        }

        if ((request.Rules ?? []).Select(ObjectGroupResolver.Problem).FirstOrDefault(p => p is not null) is { } rule)
        {
            return Results.Problem(rule, statusCode: StatusCodes.Status400BadRequest);
        }

        if ((request.Members ?? []).FirstOrDefault(m => string.IsNullOrWhiteSpace(m.NativeId)) is not null)
        {
            return Results.Problem("A member needs the id of its VM or computer.", statusCode: StatusCodes.Status400BadRequest);
        }

        return null;
    }

    private static void Apply(ObjectGroupEntity group, SaveObjectGroupDto request)
    {
        group.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        foreach (var member in (request.Members ?? []).DistinctBy(m => (m.NativeId.Trim().ToLowerInvariant(), m.Instance?.Trim().ToLowerInvariant())))
        {
            group.Members.Add(new ObjectGroupMemberEntity
            {
                GroupId = group.Id, NativeId = member.NativeId.Trim(), Instance = string.IsNullOrWhiteSpace(member.Instance) ? null : member.Instance.Trim(), Name = member.Name,
            });
        }

        foreach (var rule in (request.Rules ?? []).DistinctBy(r => (r.Kind, r.Value?.Trim())))
        {
            group.Rules.Add(new ObjectGroupRuleEntity { GroupId = group.Id, Kind = rule.Kind, Value = rule.Value?.Trim() ?? string.Empty });
        }
    }

    private static ObjectGroupDto ToDto(ObjectGroupEntity g, int count, IReadOnlyList<string> usedBy) => new(
        g.Id, g.Name, g.Description, [.. g.Members.Select(m => new ObjectGroupMemberDto(m.NativeId, m.Instance, m.Name))], [.. g.Rules.Select(r => new ObjectGroupRuleDto(r.Kind, r.Value))],
        count, usedBy);

    private static IResult NotFound(Guid id) => Results.Problem($"There is no object group {id}.", statusCode: StatusCodes.Status404NotFound);

    private static void Log(ILoggerFactory logs, HttpContext http, string what) =>
        logs.CreateLogger("Backdafuckup.Security").LogInformation("{User} {What}", http.User.Identity?.Name ?? "someone", what);
}
