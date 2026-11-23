using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>
/// Users and their roles (spec 2026-11-22-2200, phase B), for administrators: local users are created here; every user
/// has one role. The last local administrator that is not locked cannot be demoted, locked or deleted: it is the way in
/// when a directory or identity provider is down. Every change renews the user's security stamp, so a cookie with the
/// old role stops working within a minute; API tokens read the role at each request anyway.
/// </summary>
public static class UserEndpoints
{
    public static void MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var users = app.MapGroup("/api/users");
        users.MapGet("/", async (UserManager<AppUser> manager, AppDbContext db, HttpContext http, TimeProvider time, CancellationToken ct) =>
        {
            var me = manager.GetUserId(http.User);
            var roles = await RolesByUserAsync(db, ct);
            var list = await db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct);
            var scoped = (await (from a in db.ScopedRoleAssignments join g in db.ObjectGroups on a.GroupId equals g.Id select new { a.UserId, a.Role, a.GroupId, g.Name, a.Source }).ToListAsync(ct))
                .GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => g.OrderBy(x => x.Name).Select(x => new ScopedRoleDto(x.Role, x.GroupId, x.Name, x.Source)).ToList());
            return Results.Ok(list.Select(u => ToDto(u, roles.GetValueOrDefault(u.Id), me, time) with { Scoped = scoped.GetValueOrDefault(u.Id) ?? [] }).ToList());
        }).WithDescription("The users with their source (local, directory, identity provider), role, roles on object groups, last sign-in and whether they are locked.");

        users.MapPost("/", async (CreateUserDto request, UserManager<AppUser> manager, HttpContext http, TimeProvider time, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (UserRoles.Rank(request.Role) < 0 && request.Role != UserRoles.None)
            {
                return Results.Problem($"There is no role '{request.Role}'; choose one of {string.Join(", ", UserRoles.Ascending)} or {UserRoles.None}.", statusCode: StatusCodes.Status400BadRequest);
            }

            var user = new AppUser
            {
                Id = Guid.CreateVersion7(), UserName = request.UserName?.Trim(), DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
                Source = UserSources.Local,
            };
            var created = await manager.CreateAsync(user, request.Password ?? string.Empty);
            if (!created.Succeeded)
            {
                return Results.ValidationProblem(created.Errors.ToDictionary(e => e.Code, e => new[] { e.Description }));
            }

            if (request.Role != UserRoles.None)
            {
                await manager.AddToRoleAsync(user, request.Role);
            }

            Log(logs, http, $"created user {user.UserName} with the role {request.Role}");
            return Results.Ok(ToDto(user, request.Role == UserRoles.None ? null : request.Role, manager.GetUserId(http.User), time));
        }).WithDescription("Creates a local user with a role.");

        users.MapPut("/{id:guid}/role", async (Guid id, SetUserRoleDto request, UserManager<AppUser> manager, AppDbContext db, HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (UserRoles.Rank(request.Role) < 0 && request.Role != UserRoles.None)
            {
                return Results.Problem($"There is no role '{request.Role}'; choose one of {string.Join(", ", UserRoles.Ascending)} or {UserRoles.None}.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await manager.FindByIdAsync(id.ToString()) is not { } user)
            {
                return NotFound(id);
            }

            if (request.Role != UserRoles.Administrator && await IsLastAdministratorAsync(manager, db, user, ct))
            {
                return LastAdministrator(user, "get another role");
            }

            await manager.RemoveFromRolesAsync(user, [.. (await manager.GetRolesAsync(user)).Where(r => UserRoles.Rank(r) >= 0)]);
            if (request.Role != UserRoles.None)
            {
                await manager.AddToRoleAsync(user, request.Role);
            }

            await manager.UpdateSecurityStampAsync(user);
            Log(logs, http, $"set the role of {user.UserName} to {request.Role}");
            return Results.NoContent();
        }).WithDescription("Sets a user's role (one role per user; None: roles on object groups only). Refused for the last local administrator.");

        users.MapPost("/{id:guid}/password", async (Guid id, ResetPasswordDto request, UserManager<AppUser> manager, HttpContext http, ILoggerFactory logs) =>
        {
            if (await manager.FindByIdAsync(id.ToString()) is not { } user)
            {
                return NotFound(id);
            }

            if (user.Source != UserSources.Local)
            {
                return Results.Problem($"{user.UserName} signs in through {SourceName(user.Source)}; its password is set there.", statusCode: StatusCodes.Status400BadRequest);
            }

            var token = await manager.GeneratePasswordResetTokenAsync(user);
            var reset = await manager.ResetPasswordAsync(user, token, request.NewPassword ?? string.Empty);
            if (!reset.Succeeded)
            {
                return Results.ValidationProblem(reset.Errors.ToDictionary(e => e.Code, e => new[] { e.Description }));
            }

            await manager.SetLockoutEndDateAsync(user, null);
            await manager.ResetAccessFailedCountAsync(user);
            Log(logs, http, $"reset the password of {user.UserName}");
            return Results.NoContent();
        }).WithDescription("Sets a new password for a local user (and ends a lockout after failed sign-ins). The user's sessions and cookies end.");

        users.MapPost("/{id:guid}/lock", async (Guid id, UserManager<AppUser> manager, AppDbContext db, HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (await manager.FindByIdAsync(id.ToString()) is not { } user)
            {
                return NotFound(id);
            }

            if (await IsLastAdministratorAsync(manager, db, user, ct))
            {
                return LastAdministrator(user, "be locked");
            }

            await manager.SetLockoutEnabledAsync(user, true);
            await manager.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue);
            await manager.UpdateSecurityStampAsync(user);
            Log(logs, http, $"locked {user.UserName}");
            return Results.NoContent();
        }).WithDescription("Locks a user out: no sign-in, its cookies and API tokens stop working. Refused for the last local administrator.");

        users.MapPost("/{id:guid}/unlock", async (Guid id, UserManager<AppUser> manager, HttpContext http, ILoggerFactory logs) =>
        {
            if (await manager.FindByIdAsync(id.ToString()) is not { } user)
            {
                return NotFound(id);
            }

            await manager.SetLockoutEndDateAsync(user, null);
            await manager.ResetAccessFailedCountAsync(user);
            Log(logs, http, $"unlocked {user.UserName}");
            return Results.NoContent();
        }).WithDescription("Unlocks a user (also after failed sign-ins).");

        users.MapDelete("/{id:guid}", async (Guid id, UserManager<AppUser> manager, AppDbContext db, HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (await manager.FindByIdAsync(id.ToString()) is not { } user)
            {
                return NotFound(id);
            }

            if (manager.GetUserId(http.User) == user.Id.ToString())
            {
                return Results.Problem("You cannot delete yourself; another administrator can.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await IsLastAdministratorAsync(manager, db, user, ct))
            {
                return LastAdministrator(user, "be deleted");
            }

            await db.ApiTokens.Where(t => t.UserId == user.Id).ExecuteDeleteAsync(ct);
            await manager.DeleteAsync(user);
            Log(logs, http, $"deleted {user.UserName}");
            return Results.NoContent();
        }).WithDescription("Deletes a user and its API tokens. Refused for yourself and for the last local administrator.");

        app.MapPost("/api/auth/password", async (ChangePasswordDto request, UserManager<AppUser> manager, SignInManager<AppUser> signIn, HttpContext http) =>
        {
            if (await manager.GetUserAsync(http.User) is not { } user)
            {
                return Results.Unauthorized();
            }

            if (user.Source != UserSources.Local)
            {
                return Results.Problem($"You sign in through {SourceName(user.Source)}; change your password there.", statusCode: StatusCodes.Status400BadRequest);
            }

            var changed = await manager.ChangePasswordAsync(user, request.CurrentPassword ?? string.Empty, request.NewPassword ?? string.Empty);
            if (!changed.Succeeded)
            {
                return Results.ValidationProblem(changed.Errors.ToDictionary(e => e.Code, e => new[] { e.Description }));
            }

            // The other sessions end with the new security stamp; this one goes on.
            await signIn.RefreshSignInAsync(user);
            return Results.NoContent();
        }).WithDescription("Changes the signed-in local user's own password; their other sign-ins end.");
    }

    /// <summary>The user is the last local administrator that is not locked out: without it nobody gets in when the directory is down.</summary>
    internal static async Task<bool> IsLastAdministratorAsync(UserManager<AppUser> manager, AppDbContext db, AppUser user, CancellationToken ct)
    {
        if (user.Source != UserSources.Local || !await manager.IsInRoleAsync(user, UserRoles.Administrator) || await manager.IsLockedOutAsync(user))
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var others = await (from u in db.Users
                            join ur in db.UserRoles on u.Id equals ur.UserId
                            join r in db.Roles on ur.RoleId equals r.Id
                            where r.Name == UserRoles.Administrator && u.Id != user.Id && u.Source == UserSources.Local && (u.LockoutEnd == null || u.LockoutEnd <= now)
                            select u.Id).AnyAsync(ct);
        return !others;
    }

    private static async Task<Dictionary<Guid, string?>> RolesByUserAsync(AppDbContext db, CancellationToken ct) =>
        (await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id select new { ur.UserId, r.Name }).ToListAsync(ct))
            .GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => UserRoles.Highest(g.Select(x => x.Name!)));

    private static UserDto ToDto(AppUser u, string? role, string? me, TimeProvider time) => new(
        u.Id, u.UserName ?? string.Empty, u.DisplayName, u.Source, role, u.LastSignInUtc, u.LockoutEnd is { } end && end > time.GetUtcNow(), u.Id.ToString() == me);

    private static IResult NotFound(Guid id) => Results.Problem($"There is no user {id}.", statusCode: StatusCodes.Status404NotFound);

    private static IResult LastAdministrator(AppUser user, string what) => Results.Problem(
        $"{user.UserName} is the last local administrator that can sign in, and cannot {what}: it is the way in when the directory or identity provider is down. " +
        "Make another local user an administrator first.", statusCode: StatusCodes.Status409Conflict);

    private static string SourceName(string source) => source switch
    {
        UserSources.ActiveDirectory => "Active Directory",
        UserSources.Oidc => "the identity provider",
        _ => source,
    };

    private static void Log(ILoggerFactory logs, HttpContext http, string action) =>
        logs.CreateLogger("Backdafuckup.Users").LogInformation("{Actor} {Action}", http.User.Identity?.Name ?? "?", action);
}
