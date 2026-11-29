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
    }
}
