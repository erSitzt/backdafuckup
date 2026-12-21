using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The AD explorer's Sites tab: sites, subnets and site links of the configuration partition (spec 2026-12-21-1500).</summary>
public sealed class AdExplorerSiteTests : BunitContext
{
    private static readonly Guid PointId = Guid.Parse("01a2e000-0000-7000-8000-000000000021");
    private static readonly Guid ExploreId = Guid.Parse("01a2e000-0000-7000-8000-000000000022");
    private static readonly Guid MainId = Guid.Parse("01a2e000-0000-7000-8000-0000000000e1");
    private static readonly Guid BranchId = Guid.Parse("01a2e000-0000-7000-8000-0000000000e2");
    private static readonly Guid OldId = Guid.Parse("01a2e000-0000-7000-8000-0000000000e3");
    private static readonly Guid SubnetId = Guid.Parse("01a2e000-0000-7000-8000-0000000000e4");
    private static readonly Guid LinkId = Guid.Parse("01a2e000-0000-7000-8000-0000000000e5");
    private const string Domain = "DC=corp,DC=example";
    private const string Sites = "CN=Sites,CN=Configuration," + Domain;
    private readonly FakeApi _api = new();

    public AdExplorerSiteTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers[$"api/restore-points/{PointId}"] = new RestorePointDto(
            PointId, Guid.NewGuid(), Guid.NewGuid(), "Domain controllers", Guid.NewGuid(), "vm-dc1", "dc1", DateTimeOffset.Parse("2026-12-20T22:00:00Z"), "Full", "Available",
            40L << 30, 4L << 30, [], [], 2, 4L << 30, "uefi", DomainController: true, AdDomain: "corp.example");
        _api.Answers["api/ad/explores"] = new List<AdExploreDto>
        {
            new(ExploreId, Guid.NewGuid(), PointId, "dc1", DateTimeOffset.Parse("2026-12-20T22:00:00Z"), "corp.example", "dc1.corp.example", @"CORP\admin", "Ready", null, 0, 0, null,
                new AdMountDto(Domain, "dc1.corp.example", true, 180, 180, null), DateTimeOffset.UtcNow, 30),
        };
        _api.Posts[$"api/ad/explores/{ExploreId}/search"] = new AdSearchPageDto([], null, 0);
        _api.Answers[$"api/ad/explores/{ExploreId}/sites"] = new List<AdSiteObjectDto>
        {
            Site(MainId, "Main", "site", "unchanged"),
            Site(BranchId, "Branch", "site", "deleted") with { Location = "Hamburg" },
            Site(OldId, "Old", "site", "gone") with { ServersMissing = ["DC9"] },
            Site(SubnetId, "192.0.2.0/24", "subnet", "changed") with { Refs = ["Branch"], Differs = ["siteObject"] },
            Site(LinkId, "Main-Branch", "siteLink", "changed") with { Transport = "IP", Refs = ["Branch", "Main"], RefsLive = ["Main"], Cost = 100, Interval = 60, Differs = ["cost", "siteList"] },
        };
        _api.Answers[$"api/ad/explores/{ExploreId}/objects/{LinkId}"] = new AdObjectDto(
            LinkId, $"CN=Main-Branch,CN=IP,CN=Inter-Site Transports,{Sites}", $"CN=Main-Branch,CN=IP,CN=Inter-Site Transports,{Sites}", "siteLink", "changed", null,
            $"CN=IP,CN=Inter-Site Transports,{Sites}", $"CN=IP,CN=Inter-Site Transports,{Sites}",
            [new AdAttributeDto("cost", "2.5.5.9", [new("100", null)], [new("150", null)], true, true, null, false)], [], [], null);
        _api.Posts[$"api/ad/explores/{ExploreId}/restore/plan"] = new AdRestorePlanDto("dc1.corp.example", "corp.example", []);
    }

    [Fact]
    public void The_sites_tab_lists_what_differs_and_a_restore_sends_the_chosen_objects_of_the_sites()
    {
        TestAuth.SignedIn(Services);
        var (cut, _) = Open();

        // Only differences: the unchanged site Main is not listed.
        Assert.DoesNotContain(cut.FindAll("tr"), r => r.TextContent.Contains("unchanged", StringComparison.Ordinal));
        Assert.Contains("Hamburg", Row(cut, "Branch", "deleted").TextContent, StringComparison.Ordinal);
        Assert.Contains("Domain controllers not there live: DC9", Row(cut, "Old").TextContent, StringComparison.Ordinal);
        Assert.Contains("Site: Branch", Row(cut, "192.0.2.0/24").TextContent, StringComparison.Ordinal);
        var link = Row(cut, "Main-Branch");
        Assert.Contains("Site link (IP)", link.TextContent, StringComparison.Ordinal);
        Assert.Contains("Sites: Branch, Main · cost 100 · every 60 min", link.TextContent, StringComparison.Ordinal);
        Assert.Contains("Live: Main", link.TextContent, StringComparison.Ordinal);
        Assert.Contains("differs: cost, siteList", link.TextContent, StringComparison.Ordinal);

        Row(cut, "Branch", "deleted").QuerySelector("input[type=checkbox]")!.Change(true);
        Row(cut, "192.0.2.0/24").QuerySelector("input[type=checkbox]")!.Change(true);
        Row(cut, "Old").QuerySelector("input[type=checkbox]")!.Change(true);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Restore… (3)").Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        var body = Body();
        Assert.Empty(body["objects"]!.AsArray());
        Assert.Equal(new[] { BranchId, SubnetId, OldId }.Order(), body["sites"]!.AsArray().Select(o => o!["guid"]!.GetValue<Guid>()).Order());
        Assert.True(body["recreate"]!.GetValue<bool>());
    }

    [Fact]
    public void An_object_of_the_sites_opens_from_the_configuration_partition_and_restores_as_one()
    {
        TestAuth.SignedIn(Services);
        var (cut, dialogs) = Open();

        Row(cut, "Main-Branch").Click();

        dialogs.WaitForAssertion(() => Assert.Contains("cost", dialogs.Markup, StringComparison.Ordinal));
        Assert.Contains($"api/ad/explores/{ExploreId}/objects/{LinkId}?root=config", _api.Gets);
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Restore…").Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        var site = Body()["sites"]!.AsArray().Single()!;
        Assert.Equal(LinkId, site["guid"]!.GetValue<Guid>());
        Assert.Equal(["cost"], site["attributes"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Empty(Body()["objects"]!.AsArray());
    }

    [Fact]
    public void An_older_agent_says_why_there_are_no_sites()
    {
        TestAuth.SignedIn(Services);
        _api.Answers.Remove($"api/ad/explores/{ExploreId}/sites");
        var (cut, _) = Open();

        cut.WaitForAssertion(() => Assert.Contains("mud-alert", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("No sites in the backup.", cut.Markup, StringComparison.Ordinal);
    }

    private static AdSiteObjectDto Site(Guid id, string name, string kind, string state) =>
        new(new AdEntryDto(id, $"CN={name},{Sites}", state == "gone" ? null : $"CN={name},{Sites}", name, kind, state, null, null, null, false, null, null),
            kind, null, [], [], null, null, null, null, [], []);

    private (IRenderedComponent<AdExplorer> Page, IRenderedComponent<MudDialogProvider> Dialogs) Open()
    {
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        var cut = Render<AdExplorer>(p => p.Add(e => e.RestorePointId, PointId));
        cut.WaitForAssertion(() => cut.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "Sites").Click());
        cut.WaitForAssertion(() => Assert.Contains("Sites", cut.Markup, StringComparison.Ordinal));
        return (cut, dialogs);
    }

    private JsonNode Body() =>
        JsonNode.Parse(_api.Changes.Last(c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)).Split(' ', 3)[2])!;

    private static AngleSharp.Dom.IElement Row<T>(IRenderedComponent<T> cut, params string[] texts) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("tr").First(r => r.QuerySelector("td") is not null && texts.All(t => r.TextContent.Contains(t, StringComparison.Ordinal)));

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, object> Posts { get; } = new(StringComparer.Ordinal);

        public List<string> Changes { get; } = [];

        public List<string> Gets { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var answers = Answers;
            if (request.Method == HttpMethod.Get)
            {
                lock (Gets)
                {
                    Gets.Add(request.RequestUri.PathAndQuery.TrimStart('/'));
                }
            }
            else
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (Changes)
                {
                    Changes.Add($"{request.Method} {path} {body}");
                }

                answers = Posts;
            }

            return answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
