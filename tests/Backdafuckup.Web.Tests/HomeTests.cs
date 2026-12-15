using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The home screen: the user's cards in their order and layout style, the customize page, an attention item's action.</summary>
public sealed class HomeTests : BunitContext
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 21, 40, 0, TimeSpan.Zero);
    private readonly FakeApi _api = new();

    public HomeTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
        Services.AddScoped<LiveConnection>();
        _api.Answers["api/home"] = Data;
    }

    private static HomeDto Data { get; } = new(
        Now,
        Kpis: new HomeKpisDto(44, 1, 1, 2, 118, 6, 114, "app07", Now.AddDays(-2), 48L << 40, 19L << 40, "Primary", 0.61, 38, 12, 13, "win-proxy-1 offline"),
        Attention:
        [
            new HomeAttentionDto(HomeSeverities.Error, "vm-failed", "app07 failed", "Nightly · the proxy's iSCSI login was refused", "/sessions/1",
                new HomeActionDto("Retry", "api/jobs/01a1f31e-0000-7000-8000-0000000000a1/run", "{\"objects\":[\"vm-7\"]}")),
            new HomeAttentionDto(HomeSeverities.Info, "reader-verify", "VMFS6 reader in verify mode on array01", "ESXi 7.0.3: 2 of 5 backups compared", "/infrastructure/storage-systems"),
        ],
        Upcoming: [new HomePlannedDto(Now.AddMinutes(50), "File servers", "backup", Guid.NewGuid(), "8 VM(s) · Scale-out", TimeSpan.FromMinutes(40))]);

    private static HomeLayoutStateDto Layout(string style, bool admin = true, params (string Id, bool Visible)[] cards) =>
        new(new HomeLayoutDto(style, HomeDensities.Comfortable,
            [.. cards.Select(c => new HomeCardDto(c.Id, c.Visible)), .. HomeCards.All.Where(id => cards.All(c => c.Id != id)).Select(id => new HomeCardDto(id, false))]), false, admin);

    [Fact]
    public void The_cards_show_in_the_users_order_and_only_those_are_asked_for()
    {
        _api.Answers["api/home/layout"] = Layout(HomeStyles.Overview, cards: [(HomeCards.Upcoming, true), (HomeCards.Kpis, true), (HomeCards.Attention, false)]);
        var cut = Render<Dashboard>();

        cut.WaitForAssertion(() => Assert.Equal([HomeCards.Upcoming, HomeCards.Kpis], cut.FindAll("[data-card]").Select(e => e.GetAttribute("data-card"))));
        Assert.Contains("File servers", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("app07 failed", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("api/home?cards=upcoming,kpis", _api.Gets);
        // 50 minutes from now: today, or tomorrow shortly after midnight.
        Assert.Matches(@"Last 24 hours: 45 of 48 VMs backed up, 1 failed\. Next: File servers (tomorrow )?at \d\d:\d\d\.", cut.Markup);
    }

    [Theory]
    [InlineData(HomeStyles.Overview, ".home-grid[data-style=overview]")]
    [InlineData(HomeStyles.Timeline, ".home-grid[data-style=timeline]")]
    [InlineData(HomeStyles.Wall, ".home-wall")]
    [InlineData(HomeStyles.Compact, ".home-list[data-style=compact]")]
    public void Each_layout_style_renders_its_own_arrangement(string style, string selector)
    {
        _api.Answers["api/home/layout"] = Layout(style, cards: [(HomeCards.Kpis, true), (HomeCards.Attention, true), (HomeCards.Timeline, true)]);
        var cut = Render<Dashboard>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(selector)));

        if (style == HomeStyles.Timeline)
        {
            // The timeline layout's "Up next" and attention beside the time line come along even when their cards are hidden.
            Assert.Contains(_api.Gets, g => g.StartsWith("api/home?cards=", StringComparison.Ordinal) && g.Contains(HomeCards.Upcoming, StringComparison.Ordinal));
            cut.WaitForAssertion(() => Assert.Contains("File servers in 50 min", cut.Markup, StringComparison.Ordinal));
        }
        else if (style == HomeStyles.Wall)
        {
            Assert.Contains("app07 failed", cut.Markup, StringComparison.Ordinal);
            Assert.Single(cut.FindAll("a[href='/wall']"));
        }
        else if (style == HomeStyles.Compact)
        {
            // One line per card with its summary; a click opens the card in place.
            Assert.Contains("1 errors, 0 warnings · app07 failed", cut.Markup, StringComparison.Ordinal);
            Assert.Empty(cut.FindAll(".att-row"));
            cut.FindAll(".home-list-row")[1].Click();
            cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".att-row").Count));
        }
    }

    [Theory]
    [InlineData(UserRoles.RestoreOperator, "/backups")]
    [InlineData(UserRoles.SqlPublisher, "/sql/databases")]
    public void Roles_on_groups_only_start_on_their_own_page_without_asking_for_the_home_cards(string scoped, string start)
    {
        // The home cards cover every VM and job: the server refuses them to roles on object groups.
        TestAuth.SignedIn(Services, UserRoles.None, scoped);
        Render<Dashboard>();
        Assert.EndsWith(start, Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri, StringComparison.Ordinal);
        Assert.DoesNotContain(_api.Gets, g => g.StartsWith("api/home", StringComparison.Ordinal));
    }

    [Fact]
    public void A_start_reads_at_a_time_tomorrow_at_a_time_or_on_a_weekday_at_a_time()
    {
        var now = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 30)));
        Assert.Equal("at 22:00", Components.Home.HomeUi.At(now.AddHours(12), now));
        Assert.Equal("tomorrow at 00:30", Components.Home.HomeUi.At(now.AddHours(14.5), now));
        Assert.Equal("on Wed at 01:00", Components.Home.HomeUi.At(now.AddHours(39), now));
    }

    [Fact]
    public async Task An_attention_items_action_calls_the_api()
    {
        _api.Answers["api/home/layout"] = Layout(HomeStyles.Overview, cards: [(HomeCards.Attention, true)]);
        _api.Answers["api/jobs/01a1f31e-0000-7000-8000-0000000000a1/run"] = new StartedDto(Guid.NewGuid());
        Render<MudPopoverProvider>();
        Render<MudSnackbarProvider>();
        var cut = Render<Dashboard>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("button"), b => b.TextContent.Trim() == "Retry"));

        // The other cards may still render after Retry shows; finding and clicking on the renderer's thread keeps a
        // render from replacing the button in between.
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Retry").Click());
        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith("POST api/jobs/01a1f31e-0000-7000-8000-0000000000a1/run ", StringComparison.Ordinal) && c.Contains("vm-7", StringComparison.Ordinal)));
    }

    [Fact]
    public void Customize_saves_the_layout_for_the_user_or_as_an_administrator_for_everyone()
    {
        var state = Layout(HomeStyles.Overview, cards: [(HomeCards.Kpis, true), (HomeCards.Attention, true)]);
        _api.Answers["api/home/layout"] = state;
        _api.Answers["api/home/layout/default"] = state.Layout;
        var cut = Render<HomeCustomize>();
        cut.WaitForAssertion(() => Assert.Equal(HomeCards.All.Count, cut.FindAll(".card-pick-row").Count));

        // The timeline style, Running now shown, Key figures moved down below Needs attention.
        cut.Find("button[data-style=timeline]").Click();
        cut.Find("[data-card=running] input[type=checkbox]").Change(true);
        cut.Find("button[aria-label='Move Key figures down']").Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save").Click();
        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith("PUT api/home/layout {", StringComparison.Ordinal)));
        var saved = JsonSerializer.Deserialize<HomeLayoutDto>(_api.Changes.Last(c => c.StartsWith("PUT api/home/layout {", StringComparison.Ordinal))["PUT api/home/layout ".Length..], JsonSerializerOptions.Web)!;
        Assert.Equal(HomeStyles.Timeline, saved.Style);
        Assert.Equal([HomeCards.Attention, HomeCards.Kpis], saved.Cards.Take(2).Select(c => c.Id));
        Assert.True(saved.Cards.Single(c => c.Id == HomeCards.Running).Visible);

        // As the default for everyone.
        Assert.Contains("Default for everyone", cut.Markup, StringComparison.Ordinal);
        cut.FindAll("input[type=radio]").Single(r => r.ParentElement!.ParentElement!.TextContent.Contains("Default for everyone", StringComparison.Ordinal)).Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save").Click();
        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith("PUT api/home/layout/default ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Who_may_not_save_the_default_is_not_offered_it()
    {
        _api.Answers["api/home/layout"] = Layout(HomeStyles.Overview, admin: false, cards: [(HomeCards.Kpis, true)]);
        var cut = Render<HomeCustomize>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".card-pick-row")));
        Assert.DoesNotContain("Default for everyone", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_home_styles_do_not_reuse_a_class_the_console_styles_define()
    {
        // app.css's ".legend" (a 10 px swatch) once shrank the time line's legend to 10 px, its entries spilled out of the card.
        var css = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", "Backdafuckup.Web", "wwwroot", "css");
        Assert.Empty(OwnClasses(Path.Combine(css, "home.css")).Intersect(OwnClasses(Path.Combine(css, "app.css"))));
    }

    /// <summary>The classes a style sheet's selectors start a compound with (".a.b" gives "a"; "b" only refines it).</summary>
    private static HashSet<string> OwnClasses(string path)
    {
        // Without comments and declarations (the innermost braces) only selectors and at-rules are left.
        var css = Regex.Replace(Regex.Replace(File.ReadAllText(path), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline), @"\{[^{}]*\}", ";");
        return [.. Regex.Matches(css, @"(?<![\w-])\.([A-Za-z_][\w-]*)").Select(m => m.Groups[1].Value)];
    }

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>Answers requests from a table of paths (without the query); records GETs with their query and every change.</summary>
    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<string> Gets { get; } = [];

        public List<string> Changes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            lock (Changes)
            {
                if (request.Method == HttpMethod.Get)
                {
                    Gets.Add(Uri.UnescapeDataString(request.RequestUri.PathAndQuery.TrimStart('/')));
                }
                else
                {
                    Changes.Add($"{request.Method} {path} {request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult()}");
                }
            }

            return Task.FromResult(Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
