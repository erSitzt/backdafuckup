using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Home;
using Microsoft.AspNetCore.Identity;

namespace Backdafuckup.Server.Api;

/// <summary>The home screen: its data per card, and each user's layout (and the default for everyone).</summary>
public static class HomeEndpoints
{
    public static void MapHomeEndpoints(this IEndpointRouteBuilder app)
    {
        var home = app.MapGroup("/api/home");

        home.MapGet("/", async (string? cards, HomeService service, HttpContext http, CancellationToken ct) =>
        {
            var wanted = cards is null
                ? HomeCards.All
                : [.. cards.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(HomeCards.All.Contains)];
            return Results.Ok(await service.GetAsync(wanted, http.User.IsInRole(Security.AppRoles.Administrator), ct));
        }).WithDescription("The home screen's data; cards=kpis,attention,… fills only those sections (none given: all). Card ids: " + string.Join(", ", HomeCards.All) + ".");

        home.MapGet("/layout", async (HttpContext http, UserManager<AppUser> users, HomeLayouts layouts, CancellationToken ct) =>
            await CurrentAsync(http, users) is { } user
                ? Results.Ok(await layouts.GetAsync(user.Id, user.Administrator, ct))
                : Results.Unauthorized())
            .WithDescription("The caller's home screen layout: their own, else the default for everyone, else the built-in one.");

        home.MapPut("/layout", async (HomeLayoutDto layout, HttpContext http, UserManager<AppUser> users, HomeLayouts layouts, CancellationToken ct) =>
        {
            if (HomeLayouts.Validate(layout) is { } problem)
            {
                return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
            }

            return await CurrentAsync(http, users) is { } user ? Results.Ok(await layouts.SaveAsync(user.Id, user.Administrator, layout, ct)) : Results.Unauthorized();
        }).WithDescription("Saves the caller's own home screen layout (cards the server does not know are dropped, the others it knows appended hidden).");

        home.MapDelete("/layout", async (HttpContext http, UserManager<AppUser> users, HomeLayouts layouts, CancellationToken ct) =>
            await CurrentAsync(http, users) is { } user
                ? Results.Ok(await layouts.ResetAsync(user.Id, user.Administrator, ct))
                : Results.Unauthorized())
            .WithDescription("Forgets the caller's own layout; the default for everyone applies again.");

        home.MapPut("/layout/default", async (HomeLayoutDto layout, HttpContext http, UserManager<AppUser> users, HomeLayouts layouts, CancellationToken ct) =>
        {
            if (await CurrentAsync(http, users) is not { } user)
            {
                return Results.Unauthorized();
            }

            if (!user.Administrator)
            {
                return Results.Problem("Only administrators may save the home screen layout for everyone.", statusCode: StatusCodes.Status403Forbidden);
            }

            if (HomeLayouts.Validate(layout) is { } problem)
            {
                return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Ok(await layouts.SaveDefaultAsync(layout, ct));
        }).WithDescription("Saves the home screen layout for everyone who has none of their own (administrators only).");
    }

    private static async Task<(Guid Id, bool Administrator)?> CurrentAsync(HttpContext http, UserManager<AppUser> users)
    {
        if (await users.GetUserAsync(http.User) is not { } user)
        {
            return null;
        }

        return (user.Id, await users.IsInRoleAsync(user, AuthEndpoints.AdministratorRole));
    }
}
