using Backdafuckup.Contracts;
using Backdafuckup.Server.Ad;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>
/// Active Directory: open a restore point's directory on a live DC (explore session), browse and search it, and compare
/// objects with the live directory. Explore sessions belong to the user who opened them.
/// </summary>
public static class AdEndpoints
{
    public static void MapAdEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/ad");

        group.MapGet("/restore-points/{id:guid}/targets", async (Guid id, AdExplores explores, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var scope = await http.ScopeAsync();
            if (await RefusalAsync(db, scope, id, null, ct) is { } refusal)
            {
                return ObjectScopeExtensions.Forbidden(refusal);
            }

            return await Handle(async () =>
            {
                var targets = await explores.TargetsAsync(id, ct);
                if (!scope.Unlimited(UserRoles.RestoreOperator))
                {
                    // Roles on object groups: the DCs of the groups (the explore opens there, and a restore writes there).
                    var agents = await db.Agents.AsNoTracking().Where(a => a.DomainRole == 4 || a.DomainRole == 5).ToListAsync(ct);
                    var allowed = new HashSet<Guid>();
                    foreach (var agent in agents)
                    {
                        if (scope.Allows(UserRoles.RestoreOperator, await ScopeQueries.AgentObjectAsync(db, agent, ct)))
                        {
                            allowed.Add(agent.Id);
                        }
                    }

                    targets = [.. targets.Where(t => allowed.Contains(t.AgentId))];
                }

                return Results.Ok(targets);
            });
        });

        group.MapPost("/explores", async (OpenAdExploreDto request, AdExplores explores, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (await RefusalAsync(db, await http.ScopeAsync(), request.RestorePointId, request.AgentId, ct) is { } refusal)
            {
                return ObjectScopeExtensions.Forbidden(refusal);
            }

            return await Handle(async () => Results.Ok(explores.ToDto(await explores.OpenAsync(request, User(http), ct))));
        });

        group.MapGet("/explores", (AdExplores explores, HttpContext http) =>
            Results.Ok(explores.ForUser(User(http)).Select(explores.ToDto).ToList()));

        group.MapGet("/explores/{id:guid}", (Guid id, AdExplores explores, HttpContext http) =>
            Handle(() => Task.FromResult(Results.Ok(explores.ToDto(explores.Get(id, User(http)))))));

        group.MapDelete("/explores/{id:guid}", (Guid id, AdExplores explores, HttpContext http) =>
            Handle(async () =>
            {
                await explores.CloseByUserAsync(explores.Get(id, User(http)), User(http));
                return Results.NoContent();
            }));

        group.MapGet("/explores/{id:guid}/tree", (Guid id, string? dn, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.TreeAsync(explores.Get(id, User(http)), dn, ct))));

        group.MapPost("/explores/{id:guid}/search", (Guid id, AdSearchDto search, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.SearchAsync(explores.Get(id, User(http)), search, ct))));

        group.MapGet("/explores/{id:guid}/objects/{guid:guid}", (Guid id, Guid guid, string? root, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.ObjectAsync(explores.Get(id, User(http)), guid, ct, root))));

        group.MapGet("/explores/{id:guid}/sites", (Guid id, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.SitesAsync(explores.Get(id, User(http)), ct))));

        group.MapGet("/explores/{id:guid}/gpos", (Guid id, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.GposAsync(explores.Get(id, User(http)), ct))));

        group.MapGet("/explores/{id:guid}/dns/zones", (Guid id, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.DnsZonesAsync(explores.Get(id, User(http)), ct))));

        group.MapGet("/explores/{id:guid}/dns/zones/{guid:guid}", (Guid id, Guid guid, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.DnsZoneAsync(explores.Get(id, User(http)), guid, ct))));

        group.MapPost("/explores/{id:guid}/dns/zones/{guid:guid}/names", (Guid id, Guid guid, AdDnsNamesQueryDto query, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.DnsNamesAsync(explores.Get(id, User(http)), guid, query, ct))));

        // The preview writes nothing; the restore needs the live domain typed as confirmation.
        // Only administrators (EndpointRoles): AD DS stops on the domain controller.
        group.MapPost("/explores/{id:guid}/authoritative/check", (Guid id, AdAuthoritativeRequestDto request, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.CheckAuthoritativeAsync(explores.Get(id, User(http)), request, ct))));

        group.MapPost("/explores/{id:guid}/authoritative", (Guid id, AdAuthoritativeRequestDto request, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(new { sessionId = await explores.RestoreAuthoritativelyAsync(explores.Get(id, User(http)), request, User(http), ct) })));

        group.MapPost("/explores/{id:guid}/restore/plan", (Guid id, AdRestoreRequestDto request, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(await explores.PlanAsync(explores.Get(id, User(http)), request, ct))));

        group.MapPost("/explores/{id:guid}/restore", (Guid id, AdRestoreRequestDto request, AdExplores explores, HttpContext http, CancellationToken ct) =>
            Handle(async () => Results.Ok(new StartedDto(await explores.RestoreAsync(explores.Get(id, User(http)), request, User(http), ct)))));
    }

    private static string User(HttpContext http) => http.User.Identity?.Name ?? "user";

    private static async Task<IResult> Handle(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (TimeoutException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>
    /// Why the user may not open the restore point's directory on the DC of the agent, or null: Restore operator, or a role
    /// on groups that hold both the backed-up DC and the live one (an AD restore writes into the live DC).
    /// </summary>
    private static async Task<string?> RefusalAsync(AppDbContext db, UserScope scope, Guid pointId, Guid? agentId, CancellationToken ct)
    {
        if (scope.Unlimited(UserRoles.RestoreOperator) || await db.RestorePoints.AsNoTracking().FirstOrDefaultAsync(r => r.Id == pointId, ct) is not { } point)
        {
            return null;
        }

        if (scope.PointRefusal(point, UserRoles.RestoreOperator, $"open the directory of {point.VmName}") is { } refusal)
        {
            return refusal;
        }

        return agentId is { } id && await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) is { } agent
               && !scope.Allows(UserRoles.RestoreOperator, await ScopeQueries.AgentObjectAsync(db, agent, ct))
            ? scope.Refusal(UserRoles.RestoreOperator, $"open a directory backup on {agent.HostName}")
            : null;
    }
}
