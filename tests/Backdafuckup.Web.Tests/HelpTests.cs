using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The help drawer, manual links, terms and empty states (spec 2026-11-29-1617).</summary>
public sealed class HelpTests : BunitContext
{
    private static readonly HelpPageTopicDto JobsTopic = new("jobs", "Backup Jobs", ["/jobs"], "<p>What is backed up.</p>",
    [
        new(HelpAudiences.Everyone, ["See <strong>Last result</strong>."]),
        new(HelpAudiences.RestoreOperator, ["Restore tip."]),
        new(HelpAudiences.Operator, ["The play button runs a job."]),
        new(HelpAudiences.Administrator, ["<strong>New job</strong> creates one."]),
    ], "backup-jobs#run-a-job-now");

    private static readonly HelpPageTopicDto EditorTopic = new("job-editor", "Backup job", ["/jobs/new", "/jobs/{Id:guid}"], "<p>The steps.</p>", [], null);

    private static readonly HelpBundleDto Bundle = new("en",
        new HelpChapterInfoDto("index", "Manual", [HelpAudiences.Everyone], HelpGroups.Start, 0, []),
        [new HelpChapterInfoDto("backup-jobs", "Backup jobs", [HelpAudiences.Administrator, HelpAudiences.Operator], HelpGroups.BackUp, 20, [new("run-a-job-now", "Run a job now", 2)])],
        [JobsTopic, EditorTopic],
        [new HelpTermDto("cbt", "CBT", "Changed block tracking: the hypervisor notes what changed.", "<p>Changed block tracking.</p>")],
        [new HelpTourStepDto("welcome", "Welcome", "This tour."), new HelpTourStepDto("home", "Home", "What needs attention."), new HelpTourStepDto("ready", "Ready", "That is it.")]);

    private readonly FakeApi _api = new();

    public HelpTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://localhost/") }));
        Services.AddScoped<HelpState>();
        _api.Answers["api/help/bundle?lang=en"] = Bundle;
        _api.Answers["api/help/chapters/backup-jobs?lang=en&section=run-a-job-now"] = new HelpChapterDto("backup-jobs", "Backup jobs", [HelpAudiences.Operator], HelpGroups.BackUp,
            "<h2 id=\"run-a-job-now\">Run a job now</h2><p>The play button.</p>", [new("run-a-job-now", "Run a job now", 2)], "run-a-job-now");
    }

    [Theory]
    [InlineData("/jobs", "jobs")]
    [InlineData("jobs?x=1", "jobs")]
    [InlineData("/jobs/new", "job-editor")]
    [InlineData("/jobs/0195f3a4-2a7b-7c1e-9d4f-3b2a1c0d9e8f", "job-editor")]
    [InlineData("/jobs/not-a-guid", null)]
    [InlineData("/backups", null)]
    public void Page_help_is_found_by_the_routes_of_the_page(string path, string? key) =>
        Assert.Equal(key, HelpRoutes.Match(Bundle.Pages, path)?.Key);

    [Theory]
    [InlineData("/help/backup-jobs#run", "backup-jobs#run")]
    [InlineData("/help#start", "index#start")]
    [InlineData("/help", "index")]
    [InlineData("glossary#cbt", "glossary#cbt")]
    public void Help_addresses_and_targets_convert_both_ways(string address, string target)
    {
        Assert.Equal(target, HelpState.Normalize(address));
        Assert.Equal(address.StartsWith('/') ? address : "/help/" + address, HelpState.Address(target));
    }

    [Theory]
    [InlineData(UserRoles.ReadOnly, new[] { HelpAudiences.Everyone })]
    [InlineData(UserRoles.Operator, new[] { HelpAudiences.Everyone, HelpAudiences.RestoreOperator, HelpAudiences.Operator })]
    [InlineData(UserRoles.Administrator, new[] { HelpAudiences.Everyone, HelpAudiences.RestoreOperator, HelpAudiences.Operator, HelpAudiences.Administrator })]
    public void The_drawer_shows_the_page_help_with_the_tips_of_the_readers_roles(string role, string[] audiences)
    {
        TestAuth.SignedIn(Services, role);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/jobs");
        var help = Services.GetRequiredService<HelpState>();
        help.ShowPage();
        var cut = Render<HelpDrawer>();
        cut.WaitForAssertion(() => Assert.Contains("What is backed up.", cut.Markup, StringComparison.Ordinal));
        Assert.Equal("Backup Jobs", cut.Find(".help-drawer-title").TextContent);
        Assert.Equal(audiences, help.TipsFor(JobsTopic).Select(t => t.Audience));
        Assert.Contains("Last result", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(audiences.Contains(HelpAudiences.Operator), cut.Markup.Contains("The play button runs a job.", StringComparison.Ordinal));
        Assert.Equal(audiences.Contains(HelpAudiences.Administrator), cut.Markup.Contains("New job", StringComparison.Ordinal));
        Assert.Equal(audiences.Contains(HelpAudiences.Operator), cut.Markup.Contains("As operator", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_manual_language_is_chosen_under_Your_Account_and_the_help_follows_it()
    {
        TestAuth.SignedIn(Services, UserRoles.Operator);
        HelpLanguageOptionDto[] languages = [new("en", "English"), new("de", "Deutsch")];
        _api.Answers["api/help/language"] = new HelpLanguageDto("en", languages);
        _api.Answers["PUT api/help/language"] = new HelpLanguageDto("de", languages);
        var german = new HelpPageTopicDto("jobs", "Backup Jobs", ["/jobs"], "<p>Was gesichert wird.</p>",
            [new(HelpAudiences.Everyone, ["Siehe <strong>Last result</strong>."]), new(HelpAudiences.Operator, ["Der Play-Knopf startet einen Job."])], "backup-jobs#run-a-job-now");
        _api.Answers["api/help/bundle?lang=de"] = Bundle with { Language = "de", Pages = [german, EditorTopic] };
        Render<MudPopoverProvider>();
        var account = Render<Backdafuckup.Web.Pages.Account>();
        account.WaitForAssertion(() => Assert.Contains("Manual language", account.Markup, StringComparison.Ordinal));
        var select = account.FindComponent<MudSelect<string>>();
        Assert.Contains("English", account.Markup, StringComparison.Ordinal);

        await account.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync("de"));
        account.WaitForAssertion(() => Assert.Contains("api/help/bundle?lang=de", _api.Requests.Select(r => r[(r.IndexOf(' ') + 1)..])));
        Assert.Contains("PUT api/help/language", _api.Requests);
        var help = Services.GetRequiredService<HelpState>();
        Assert.Equal("de", help.Language);

        // The drawer shows the German page help with German captions.
        Services.GetRequiredService<NavigationManager>().NavigateTo("/jobs");
        help.ShowPage();
        var drawer = Render<HelpDrawer>();
        drawer.WaitForAssertion(() => Assert.Contains("Was gesichert wird.", drawer.Markup, StringComparison.Ordinal));
        Assert.Contains("Als Operator", drawer.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("As operator", drawer.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sql_publisher_on_groups_reads_the_sql_publisher_tips_only()
    {
        TestAuth.SignedIn(Services, UserRoles.None, UserRoles.SqlPublisher);
        var help = Services.GetRequiredService<HelpState>();
        Assert.Equal([HelpAudiences.Everyone, HelpAudiences.SqlPublisher], help.Audiences.OrderBy(a => HelpAudiences.Ascending.ToList().IndexOf(a)));
    }

    [Fact]
    public void Read_more_shows_the_manual_section_in_the_drawer_and_navigation_brings_the_page_help_back()
    {
        TestAuth.SignedIn(Services, UserRoles.Operator);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/jobs");
        var help = Services.GetRequiredService<HelpState>();
        help.ShowPage();
        var cut = Render<HelpDrawer>();
        cut.WaitForAssertion(() => cut.FindAll("button").First(b => b.TextContent.Contains("Read more", StringComparison.Ordinal)).Click());
        cut.WaitForAssertion(() => Assert.Contains("The play button.", cut.Markup, StringComparison.Ordinal));
        Assert.Equal(HelpView.Section, help.View);
        Assert.Equal("Run a job now", cut.Find(".help-drawer-title").TextContent);

        navigation.NavigateTo("/jobs/new");
        cut.WaitForAssertion(() => Assert.Equal("Backup job", cut.Find(".help-drawer-title").TextContent));
        Assert.Equal(HelpView.Page, help.View);
    }

    [Fact]
    public async Task The_tour_points_at_its_elements_and_shows_the_first_and_last_stop_in_the_middle()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var help = Services.GetRequiredService<HelpState>();
        var requested = 0;
        help.TourRequested += () => requested++;
        await help.LoadAsync();
        Assert.Equal([null, "[data-tour=\"home\"]", null], help.TourStops().Select(s => s.Selector));
        Assert.Equal("What needs attention.", help.TourStops()[1].Text);

        help.ShowPage();
        help.RequestTour();
        Assert.False(help.Open);
        Assert.Equal(1, requested);
    }

    [Fact]
    public void Getting_started_shows_the_steps_to_administrators_until_they_are_done_or_hidden()
    {
        GettingStartedStepDto Step(string id, bool done, bool optional = false, bool isChecked = true) =>
            new(id, $"Step {id}", "What to do.", "/x", "backup-jobs#run-a-job-now", done, optional, isChecked, false);
        _api.Answers["api/help/getting-started"] = new GettingStartedDto([Step("repository", true), Step("job", false), Step("users", false, optional: true), Step("key", false, isChecked: false)], false);
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        var cut = Render<Backdafuckup.Web.Components.Home.GettingStartedPanel>();
        cut.WaitForAssertion(() => Assert.Contains("1 of 4 done", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("optional", cut.Markup, StringComparison.Ordinal);
        // Only the step without a sign in the catalog can be marked by hand.
        Assert.Single(cut.FindAll("button"), b => b.TextContent.Contains("Mark as done", StringComparison.Ordinal));
        Assert.Equal(4, cut.FindAll("a.manual-link").Count);
    }

    [Theory]
    [InlineData(UserRoles.Operator, false, false)]
    [InlineData(UserRoles.Administrator, true, false)]
    [InlineData(UserRoles.Administrator, false, true)]
    public void Getting_started_stays_away_for_others_when_hidden_and_when_complete(string role, bool hidden, bool complete)
    {
        _api.Answers["api/help/getting-started"] = new GettingStartedDto(
            [new GettingStartedStepDto("repository", "Add a repository", "x", "/x", "repositories", complete, false, true, false)], hidden);
        TestAuth.SignedIn(Services, role);
        var cut = Render<Backdafuckup.Web.Components.Home.GettingStartedPanel>();
        Assert.DoesNotContain("Getting started", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_term_has_its_glossary_summary_as_tooltip_and_opens_its_entry()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var cut = Render<Term>(p => p.Add(t => t.Key, "cbt"));
        cut.WaitForAssertion(() => Assert.Equal("Changed block tracking: the hypervisor notes what changed.", cut.FindComponent<MudTooltip>().Instance.Text));
        Assert.Equal("CBT", cut.Find(".term").TextContent);
        cut.Find(".term").Click();
        var help = Services.GetRequiredService<HelpState>();
        Assert.True(help.Open);
        Assert.Equal((HelpView.Term, "cbt"), (help.View, help.TermId));
    }

    [Fact]
    public void An_empty_state_says_what_to_do_and_links_into_the_manual()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var cut = Render<EmptyState>(p => p
            .Add(e => e.Title, "No backup job yet.")
            .Add(e => e.Text, "A job says what is backed up, where to and when.")
            .Add(e => e.Manual, "backup-jobs#create-a-backup-job")
            .AddChildContent("<button>New job</button>"));
        Assert.Contains("No backup job yet.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("New job", cut.Markup, StringComparison.Ordinal);
        var link = cut.Find("a.manual-link");
        Assert.Equal("/help/backup-jobs#create-a-backup-job", link.GetAttribute("href"));
        link.Click();
        var help = Services.GetRequiredService<HelpState>();
        Assert.Equal((HelpView.Section, "backup-jobs#create-a-backup-job"), (help.View, help.Target));
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        /// <summary>Answers by path, or by "METHOD path" for a method of its own.</summary>
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        /// <summary>The requests in order, as "METHOD path".</summary>
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery.TrimStart('/'));
            lock (Requests)
            {
                Requests.Add($"{request.Method} {path}");
            }

            return Task.FromResult(Answers.TryGetValue($"{request.Method} {path}", out var answer) || Answers.TryGetValue(path, out answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
