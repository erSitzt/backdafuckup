using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Help;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>The user manual and the console's context help (spec 2026-11-29-1617); for every signed-in user.</summary>
public static class HelpEndpoints
{
    /// <summary>The user preference that remembers the guided tour was seen.</summary>
    public const string TourPreferenceKey = "help.tour";

    /// <summary>The user preference with the language the user reads the manual in (<c>{"language":"de"}</c>; none: English).</summary>
    public const string LanguagePreferenceKey = "help.language";

    public static void MapHelpEndpoints(this IEndpointRouteBuilder app)
    {
        var help = app.MapGroup("/api/help");

        help.MapGet("/images/{name}", (string name, ManualLibrary manual, HttpContext http) =>
            {
                if (manual.Image(name) is not { } bytes)
                {
                    return Results.NotFound();
                }

                // The pictures change only with the server version.
                http.Response.Headers.CacheControl = "private, max-age=86400";
                return Results.File(bytes, "image/png");
            })
            .WithDescription("A picture of the manual (an example screen) by its file name, e.g. home.png.");

        help.MapGet("/bundle", (string? lang, ManualLibrary manual) => Results.Ok(manual.For(lang).Bundle))
            .WithDescription("Everything the console's help needs at once: the manual's table of contents, the help of every page with tips per audience, the glossary and the guided tour. lang: a language (English where not translated).");

        help.MapGet("/chapters/{slug}", (string slug, string? section, string? lang, ManualLibrary manual) =>
            manual.For(lang).Chapter(slug, section) is { } chapter
                ? Results.Ok(chapter)
                : Results.Problem(section is null ? $"The manual has no chapter '{slug}'." : $"The chapter '{slug}' has no section '{section}'.", statusCode: StatusCodes.Status404NotFound))
            .WithDescription("A chapter of the manual as HTML, or only its section (the heading with the given id and what follows it up to the next heading of its level).");

        help.MapGet("/search", (string? q, string? lang, ManualLibrary manual) => Results.Ok(manual.For(lang).Search(q)))
            .WithDescription("Sections of the manual and glossary entries that contain every word of q, the best first (at most 20).");

        help.MapGet("/getting-started", async (GettingStarted steps, CancellationToken ct) => Results.Ok(await steps.GetAsync(ct)))
            .WithDescription("The first steps of a new installation with what is done (from the catalog, or marked by hand), for the getting-started card on Home.");

        help.MapPut("/getting-started", async (GettingStartedUpdateDto update, GettingStarted steps, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await steps.UpdateAsync(update, ct));
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        }).WithDescription("Hides or shows the getting-started card for everyone, or marks a step done by hand (Step and Marked).");

        help.MapGet("/tour", async (HttpContext http, UserManager<AppUser> users, IDbContextFactory<AppDbContext> dbFactory, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(http.User) is not { } user)
            {
                return Results.Unauthorized();
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var seen = await db.UserPreferences.AnyAsync(p => p.UserId == user.Id && p.Key == TourPreferenceKey, ct);
            return Results.Ok(new HelpTourStateDto(seen));
        }).WithDescription("Whether the caller has seen (or closed) the guided tour; the console starts it once otherwise.");

        help.MapPut("/tour", async (HelpTourStateDto state, HttpContext http, UserManager<AppUser> users, IDbContextFactory<AppDbContext> dbFactory, TimeProvider time, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(http.User) is not { } user)
            {
                return Results.Unauthorized();
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var row = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == user.Id && p.Key == TourPreferenceKey, ct);
            if (state.Seen && row is null)
            {
                db.UserPreferences.Add(new UserPreferenceEntity { UserId = user.Id, Key = TourPreferenceKey, Value = "{\"seen\":true}", UpdatedUtc = time.GetUtcNow() });
            }
            else if (!state.Seen && row is not null)
            {
                db.UserPreferences.Remove(row);
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(state);
        }).WithDescription("Remembers that the caller has seen the guided tour (Seen: false shows it again at the next sign-in).");

        help.MapGet("/language", async (HttpContext http, UserManager<AppUser> users, IDbContextFactory<AppDbContext> dbFactory, ManualLibrary manual, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(http.User) is not { } user)
            {
                return Results.Unauthorized();
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var row = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == user.Id && p.Key == LanguagePreferenceKey, ct);
            var language = row is null ? ManualLibrary.DefaultLanguage : StoredLanguage(row.Value);
            return Results.Ok(new HelpLanguageDto(manual.Languages.Contains(language) ? language : ManualLibrary.DefaultLanguage, manual.LanguageOptions));
        }).WithDescription("The language the caller reads the manual in (English unless chosen otherwise) and the languages the manual has. "
                           + "The console passes it as lang to bundle, chapters and search.");

        help.MapPut("/language", async (HelpLanguageDto request, HttpContext http, UserManager<AppUser> users, IDbContextFactory<AppDbContext> dbFactory, ManualLibrary manual, TimeProvider time, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(http.User) is not { } user)
            {
                return Results.Unauthorized();
            }

            var language = (request.Language ?? "").Trim().ToLowerInvariant();
            if (!manual.Languages.Contains(language))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                    detail: $"The manual has no language '{request.Language}'; it has {string.Join(", ", manual.Languages)}.");
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var row = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == user.Id && p.Key == LanguagePreferenceKey, ct);
            var value = System.Text.Json.JsonSerializer.Serialize(new { language });
            if (language == ManualLibrary.DefaultLanguage)
            {
                if (row is not null)
                {
                    db.UserPreferences.Remove(row);
                }
            }
            else if (row is null)
            {
                db.UserPreferences.Add(new UserPreferenceEntity { UserId = user.Id, Key = LanguagePreferenceKey, Value = value, UpdatedUtc = time.GetUtcNow() });
            }
            else
            {
                row.Value = value;
                row.UpdatedUtc = time.GetUtcNow();
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(new HelpLanguageDto(language, manual.LanguageOptions));
        }).WithDescription("Sets the language the caller reads the manual in (one of the manual's languages, e.g. en or de); it applies on every device.");
    }

    private static string StoredLanguage(string json)
    {
        try
        {
            using var parsed = System.Text.Json.JsonDocument.Parse(json);
            return parsed.RootElement.TryGetProperty("language", out var value) && value.GetString() is { Length: > 0 } language ? language : ManualLibrary.DefaultLanguage;
        }
        catch (System.Text.Json.JsonException)
        {
            return ManualLibrary.DefaultLanguage;
        }
    }
}
