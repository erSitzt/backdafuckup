using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Layout;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// The update check in the console (spec 2026-12-08-1342-github-releases): administrators see a newer release in the app
/// bar; About shows it to everyone, with its notes, and "Check now" for administrators.
/// </summary>
public sealed class UpdateCheckTests : BunitContext
{
    private readonly FakeApi _api = new();

    public UpdateCheckTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers["api/about"] = new AboutDto("0.3.0", "abc1234", null, Release: true);
        _api.Answers["api/about/update"] = Status("0.4.0", newer: true);
    }

    [Theory]
    [InlineData(UserRoles.Administrator, true)]
    [InlineData(UserRoles.Operator, false)]
    public void Only_administrators_see_a_newer_version_in_the_app_bar(string role, bool shown)
    {
        TestAuth.SignedIn(Services, role);
        // The layout asks the server who is signed in.
        _api.Answers["api/setup/status"] = new SetupStatusDto(false);
        _api.Answers["api/auth/me"] = new CurrentUserDto("tester", [role]);
        var cut = Render<MainLayout>(p => p.Add(l => l.Body, (Microsoft.AspNetCore.Components.RenderFragment)(_ => { })));
        cut.WaitForAssertion(() => Assert.Contains("v0.3.0", cut.Markup, StringComparison.Ordinal));
        if (shown)
        {
            cut.WaitForAssertion(() => Assert.Equal("Version 0.4.0 available", cut.Find("[data-testid='update-available']").TextContent.Trim()));
            Assert.Equal("/about#updates", cut.Find("[data-testid='update-available']").GetAttribute("href"));
        }
        else
        {
            Assert.Empty(cut.FindAll("[data-testid='update-available']"));
            Assert.DoesNotContain("GET api/about/update", _api.Requests);
        }
    }

    [Fact]
    public void No_hint_in_the_app_bar_while_the_server_is_up_to_date()
    {
        TestAuth.SignedIn(Services);
        _api.Answers["api/setup/status"] = new SetupStatusDto(false);
        _api.Answers["api/auth/me"] = new CurrentUserDto("tester", [UserRoles.Administrator]);
        _api.Answers["api/about/update"] = Status("0.3.0", newer: false);
        var cut = Render<MainLayout>(p => p.Add(l => l.Body, (Microsoft.AspNetCore.Components.RenderFragment)(_ => { })));
        cut.WaitForAssertion(() => Assert.Contains("GET api/about/update", _api.Requests));
        cut.WaitForAssertion(() => Assert.Contains("v0.3.0", cut.Markup, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("[data-testid='update-available']"));
    }

    [Fact]
    public void About_shows_the_newer_release_with_its_notes_and_check_now_asks_again()
    {
        TestAuth.SignedIn(Services);
        Render<MudPopoverProvider>();
        Render<MudSnackbarProvider>();
        var cut = Render<About>();
        cut.WaitForAssertion(() => Assert.Contains("is published", cut.Find("[data-testid='updates']").TextContent, StringComparison.Ordinal));
        var updates = cut.Find("[data-testid='updates']");
        Assert.Contains("backdafuckup 0.4.0 is published", updates.TextContent, StringComparison.Ordinal);
        Assert.Contains("this server runs 0.3.0", updates.TextContent, StringComparison.Ordinal);
        Assert.Equal("https://github.com/erSitzt/backdafuckup/releases/tag/v0.4.0", updates.QuerySelectorAll("a").First(a => a.TextContent.Trim() == "Changes and download").GetAttribute("href"));
        Assert.NotNull(updates.QuerySelector("h2"));
        Assert.Contains("The server does not update itself", updates.TextContent, StringComparison.Ordinal);

        // Check now: up to date after all, and a failed check is named.
        _api.Answers["api/about/update/check"] = Status("0.3.0", newer: false) with { Error = "api.github.com cannot be reached: timed out" };
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Check now").Click();
        cut.WaitForAssertion(() => Assert.Contains("Up to date: 0.3.0 is the newest release.", cut.Find("[data-testid='updates']").TextContent, StringComparison.Ordinal));
        Assert.Contains("The last check failed: api.github.com cannot be reached: timed out", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("POST api/about/update/check", _api.Requests);
    }

    [Fact]
    public void A_reader_sees_the_release_but_cannot_check()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        Render<MudPopoverProvider>();
        var cut = Render<About>();
        cut.WaitForAssertion(() => Assert.Contains("backdafuckup 0.4.0 is published", cut.Find("[data-testid='updates']").TextContent, StringComparison.Ordinal));
        Assert.NotNull(cut.FindAll("button").Single(b => b.TextContent.Trim() == "Check now").Closest(".role-gate"));
    }

    private static UpdateStatusDto Status(string latest, bool newer) =>
        new("0.3.0", false, true, "erSitzt/backdafuckup", latest, $"backdafuckup {latest}", new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
            $"https://github.com/erSitzt/backdafuckup/releases/tag/v{latest}", newer ? "<h2>Changes</h2><ul><li>Known folders</li></ul>" : null, newer,
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero), null);

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            lock (Requests)
            {
                Requests.Add($"{request.Method} {path}");
            }

            if (path == "api/about/third-party")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<p>notices</p>") });
            }

            return Task.FromResult(Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
