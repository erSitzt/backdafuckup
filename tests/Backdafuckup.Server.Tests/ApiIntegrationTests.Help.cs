using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>The manual and the context help: for every signed-in user, the tour flag per user.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Help_serves_the_manual_to_signed_in_users_and_remembers_the_tour_per_user()
    {
        var anonymous = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/help/bundle", Ct)).StatusCode);

        var admin = await SignedInClientAsync();
        var bundle = await Read<HelpBundleDto>(admin.GetAsync("/api/help/bundle", Ct));
        Assert.Equal("en", bundle.Language);
        Assert.Contains(bundle.Chapters, c => c.Slug == "backup-jobs");
        Assert.Contains(bundle.Pages, p => p.Routes.Contains("/jobs"));
        Assert.Contains(bundle.Glossary, t => t.Id == "cbt");

        var section = await Read<HelpChapterDto>(admin.GetAsync("/api/help/chapters/backup-jobs?section=run-a-job-now", Ct));
        Assert.Equal("run-a-job-now", section.Section);
        Assert.Contains("id=\"run-a-job-now\"", section.Html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/help/chapters/no-such-chapter", Ct)).StatusCode);
        var hits = await Read<List<HelpSearchHitDto>>(admin.GetAsync("/api/help/search?q=active%20full", Ct));
        Assert.Contains(hits, h => h.Slug == "glossary" && h.Anchor == "active-full");

        // The example screens: shown in chapters from the server, as PNG, only by the names of the pictures.
        Assert.Contains("src=\"/api/help/images/home.png\"", (await Read<HelpChapterDto>(admin.GetAsync("/api/help/chapters/home", Ct))).Html, StringComparison.Ordinal);
        using (var picture = await admin.GetAsync("/api/help/images/home.png", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
            Assert.Equal("image/png", picture.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4e, 0x47 }, (await picture.Content.ReadAsByteArrayAsync(Ct))[..4]);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/help/images/none.png", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/help/images/..%2Findex.md", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/help/images/home.png", Ct)).StatusCode);

        // The About page's third-party components: THIRD-PARTY-NOTICES.md as HTML.
        Assert.Contains("<td>Markdig</td>", await admin.GetStringAsync("/api/about/third-party", Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/about/third-party", Ct)).StatusCode);

        // The tour: not seen, then seen for this user only.
        Assert.False((await Read<HelpTourStateDto>(admin.GetAsync("/api/help/tour", Ct))).Seen);
        await Ok(admin.PutAsJsonAsync("/api/help/tour", new HelpTourStateDto(true), Ct));
        await Ok(admin.PutAsJsonAsync("/api/help/tour", new HelpTourStateDto(true), Ct));
        Assert.True((await Read<HelpTourStateDto>(admin.GetAsync("/api/help/tour", Ct))).Seen);

        // A user without a global role (no pages but their own) reads the manual too, and has a tour flag of their own.
        var users = _factory.Services.CreateScope().ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        Assert.True((await users.CreateAsync(new AppUser { UserName = "reader" }, "another horse battery")).Succeeded);
        var reader = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, BaseAddress = new Uri("https://localhost") });
        reader.DefaultRequestHeaders.Add(ApiHeaders.Csrf, "1");
        await Ok(reader.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("reader", "another horse battery"), Ct));
        Assert.NotEmpty((await Read<HelpBundleDto>(reader.GetAsync("/api/help/bundle", Ct))).Pages);
        Assert.False((await Read<HelpTourStateDto>(reader.GetAsync("/api/help/tour", Ct))).Seen);
        await Ok(admin.PutAsJsonAsync("/api/help/tour", new HelpTourStateDto(false), Ct));
        Assert.False((await Read<HelpTourStateDto>(admin.GetAsync("/api/help/tour", Ct))).Seen);

        // The manual's language: English by default, German for this user only (on every device), an unknown one refused.
        var language = await Read<HelpLanguageDto>(admin.GetAsync("/api/help/language", Ct));
        Assert.Equal("en", language.Language);
        Assert.Equal([new HelpLanguageOptionDto("en", "English"), new HelpLanguageOptionDto("de", "Deutsch")], language.Languages);
        Assert.Equal("de", (await Read<HelpLanguageDto>(admin.PutAsJsonAsync("/api/help/language", new HelpLanguageDto("de"), Ct))).Language);
        Assert.Equal("de", (await Read<HelpLanguageDto>(admin.GetAsync("/api/help/language", Ct))).Language);
        Assert.Equal("en", (await Read<HelpLanguageDto>(reader.GetAsync("/api/help/language", Ct))).Language);
        var refused = await admin.PutAsJsonAsync("/api/help/language", new HelpLanguageDto("fr"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("no language 'fr'", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal("de", (await Read<HelpBundleDto>(admin.GetAsync("/api/help/bundle?lang=de", Ct))).Language);
        Assert.Equal("en", (await Read<HelpBundleDto>(admin.GetAsync("/api/help/bundle", Ct))).Language);
        Assert.Equal("en", (await Read<HelpLanguageDto>(admin.PutAsJsonAsync("/api/help/language", new HelpLanguageDto("en"), Ct))).Language);
        Assert.Equal("en", (await Read<HelpLanguageDto>(admin.GetAsync("/api/help/language", Ct))).Language);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/help/language", Ct)).StatusCode);
    }

    [Fact]
    public async Task Getting_started_follows_the_catalog_and_keeps_marks_and_hidden_for_everyone()
    {
        var admin = await SignedInClientAsync();
        var start = await Read<GettingStartedDto>(admin.GetAsync("/api/help/getting-started", Ct));
        Assert.Equal(["repository", "source", "credentials", "job", "backup", "restore", "users", "key"], start.Steps.Select(s => s.Id));
        Assert.False(start.Hidden);
        Assert.False(start.Complete);
        Assert.All(start.Steps, s => Assert.False(s.Done));
        Assert.True(start.Steps.Single(s => s.Id == "key").Checked); // done once an export holds every key

        // A repository and a pool: their steps are done by the catalog.
        await Read<RepositoryDto>(admin.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "gs-repo") }, Ct));
        await Read<ConnectionDto>(admin.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var now = await Read<GettingStartedDto>(admin.GetAsync("/api/help/getting-started", Ct));
        Assert.True(now.Steps.Single(s => s.Id == "repository").Done);
        Assert.True(now.Steps.Single(s => s.Id == "source").Done);
        Assert.Equal(2, now.DoneCount);

        // A step can be marked done by hand, and the mark can be taken back.
        var marked = await Read<GettingStartedDto>(admin.PutAsJsonAsync("/api/help/getting-started", new GettingStartedUpdateDto(Step: "key", Marked: true), Ct));
        Assert.True(marked.Steps.Single(s => s.Id == "key") is { Done: true, Marked: true });
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/help/getting-started", new GettingStartedUpdateDto(Step: "nope", Marked: true), Ct)).StatusCode);
        var hidden = await Read<GettingStartedDto>(admin.PutAsJsonAsync("/api/help/getting-started", new GettingStartedUpdateDto(Hidden: true), Ct));
        Assert.True(hidden.Hidden);
        Assert.True(hidden.Steps.Single(s => s.Id == "key").Marked);
        var unmarked = await Read<GettingStartedDto>(admin.PutAsJsonAsync("/api/help/getting-started", new GettingStartedUpdateDto(Step: "key", Marked: false), Ct));
        Assert.False(unmarked.Steps.Single(s => s.Id == "key").Done);
        Assert.True(unmarked.Hidden);
    }
}
