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

/// <summary>The AD explorer's Group policies tab: links in the domain and on sites, WMI filters, and what a restore sends (spec 2026-12-21-1500).</summary>
public sealed class AdExplorerGpoTests : BunitContext
{
    private static readonly Guid PointId = Guid.Parse("01a2e000-0000-7000-8000-000000000001");
    private static readonly Guid ExploreId = Guid.Parse("01a2e000-0000-7000-8000-000000000002");
    private static readonly Guid PolicyId = Guid.Parse("01a2e000-0000-7000-8000-0000000000b1");
    private static readonly Guid FilterId = Guid.Parse("01a2e000-0000-7000-8000-0000000000c1");
    private static readonly Guid GoneFilterId = Guid.Parse("01a2e000-0000-7000-8000-0000000000c2");
    private const string Domain = "DC=corp,DC=example";
    private const string Sites = "CN=Sites,CN=Configuration," + Domain;
    private readonly FakeApi _api = new();

    public AdExplorerGpoTests()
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
        var policy = new AdEntryDto(PolicyId, $"CN={{9D3C1E55-7A2B-4C11-8E0F-3B6A5D4C2E10}},CN=Policies,CN=System,{Domain}", null, "{9D3C1E55-7A2B-4C11-8E0F-3B6A5D4C2E10}",
            "groupPolicyContainer", "unchanged", null, "Branch servers", null, false, null, null);
        _api.Posts[$"api/ad/explores/{ExploreId}/search"] = new AdSearchPageDto([policy], null, 1);
        _api.Answers[$"api/ad/explores/{ExploreId}/gpos"] = new AdGpoListDto(
            [
                new(policy,
                [
                    new($"OU=Servers,{Domain}", $"OU=Servers,{Domain}", false, false, false, true, "unchanged"),
                    new($"CN=Branch,{Sites}", $"CN=Branch,{Sites}", true, false, true, false, "changed"),
                ], FilterId, null),
            ],
            [
                new(FilterId, $"CN={{42AA770B-453E-49ED-A98C-6AD647C40F6A}},CN=SOM,CN=WMIPolicy,CN=System,{Domain}", null, "{42AA770B-453E-49ED-A98C-6AD647C40F6A}",
                    "Servers only", "Member servers", [@"root\CIMv2: SELECT * FROM Win32_OperatingSystem WHERE ProductType = 3"], "deleted", null, ["Branch servers"]),
                new(GoneFilterId, $"CN={{0B7F3C1D-2E4A-4B5C-9D6E-7F8091A2B3C4}},CN=SOM,CN=WMIPolicy,CN=System,{Domain}", null, "{0B7F3C1D-2E4A-4B5C-9D6E-7F8091A2B3C4}",
                    "Laptops", null, [@"root\CIMv2: SELECT * FROM Win32_Battery"], "gone", null, []),
            ]);
        _api.Posts[$"api/ad/explores/{ExploreId}/restore/plan"] = new AdRestorePlanDto("dc1.corp.example", "corp.example", []);
    }

    [Fact]
    public void A_policy_shows_its_links_and_wmi_filter_and_a_restore_sends_the_policy_and_the_chosen_filters()
    {
        TestAuth.SignedIn(Services);
        var cut = Open();

        var row = Row(cut, "Branch servers");
        Assert.Contains("Servers", row.TextContent, StringComparison.Ordinal);
        Assert.Contains("Branch (site), enforced", row.TextContent, StringComparison.Ordinal);
        Assert.Contains("not linked live", row.TextContent, StringComparison.Ordinal);
        Assert.Contains("Servers only", row.TextContent, StringComparison.Ordinal);
        Assert.Contains("deleted", row.TextContent, StringComparison.Ordinal);
        Assert.Contains("no policy", Row(cut, "Laptops").TextContent, StringComparison.Ordinal);

        Row(cut, "Branch servers").QuerySelector("input[type=checkbox]")!.Change(true);
        Row(cut, "Laptops").QuerySelector("input[type=checkbox]")!.Change(true);
        Assert.Equal("Restore… (2)", RestoreButton(cut).TextContent.Trim());
        RestoreButton(cut).Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        var body = Body();
        var gpo = body["gpos"]!.AsArray().Single()!;
        Assert.Equal((PolicyId, true, true), (gpo["guid"]!.GetValue<Guid>(), gpo["links"]!.GetValue<bool>(), gpo["wmiFilter"]!.GetValue<bool>()));
        var filter = body["objects"]!.AsArray().Single()!;
        Assert.Equal(GoneFilterId, filter["guid"]!.GetValue<Guid>());
        Assert.True(body["recreate"]!.GetValue<bool>());
    }

    [Fact]
    public void The_wmi_filter_of_a_policy_can_be_left_out()
    {
        TestAuth.SignedIn(Services);
        var cut = Open();

        cut.FindAll("label").Single(l => l.TextContent.Contains("Bring the WMI filter back", StringComparison.Ordinal)).QuerySelector("input")!.Change(false);
        Row(cut, "Branch servers").QuerySelector("input[type=checkbox]")!.Change(true);
        RestoreButton(cut).Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        Assert.False(Body()["gpos"]!.AsArray().Single()!["wmiFilter"]!.GetValue<bool>());
    }

    [Fact]
    public void An_older_agent_lists_the_policies_alone_and_says_why()
    {
        TestAuth.SignedIn(Services);
        _api.Answers.Remove($"api/ad/explores/{ExploreId}/gpos");
        var cut = Open();

        Assert.Contains("Branch servers", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("WMI filters", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("mud-alert", cut.Markup, StringComparison.Ordinal);
    }

    private IRenderedComponent<AdExplorer> Open()
    {
        Render<MudPopoverProvider>();
        Render<MudDialogProvider>();
        var cut = Render<AdExplorer>(p => p.Add(e => e.RestorePointId, PointId));
        cut.WaitForAssertion(() => cut.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "Group policies").Click());
        cut.WaitForAssertion(() => Assert.Contains("Branch servers", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    private JsonNode Body() =>
        JsonNode.Parse(_api.Changes.Last(c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)).Split(' ', 3)[2])!;

    private static AngleSharp.Dom.IElement Row(IRenderedComponent<AdExplorer> cut, string text) =>
        cut.FindAll("tr").First(r => r.QuerySelector("td") is not null && r.TextContent.Contains(text, StringComparison.Ordinal));

    private static AngleSharp.Dom.IElement RestoreButton(IRenderedComponent<AdExplorer> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Restore…", StringComparison.Ordinal));

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, object> Posts { get; } = new(StringComparer.Ordinal);

        public List<string> Changes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var answers = Answers;
            if (request.Method != HttpMethod.Get)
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
