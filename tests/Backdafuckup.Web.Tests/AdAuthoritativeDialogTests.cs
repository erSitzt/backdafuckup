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

/// <summary>The dialog of the authoritative restore: conditions, consequences and the confirmation (spec 2026-12-22-1044).</summary>
public sealed class AdAuthoritativeDialogTests : BunitContext
{
    private static readonly Guid PointId = Guid.Parse("01a2e000-0000-7000-8000-000000000031");
    private static readonly Guid ExploreId = Guid.Parse("01a2e000-0000-7000-8000-000000000032");
    private static readonly Guid OuId = Guid.Parse("01a2e000-0000-7000-8000-0000000000f1");
    private const string Domain = "DC=corp,DC=example";
    private const string Url = "api/ad/explores/01a2e000-0000-7000-8000-000000000032/authoritative";
    private readonly FakeApi _api = new();

    private static readonly AdAuthoritativeCheckResultDto Possible = new(
        "dc2.corp.example", true, false,
        [new("partners", "Other domain controllers", "ok", "dc1.corp.example answers.", null), new("unreplicated", "Changes made on this domain controller", "note", "1 changed object(s) wait.", "The restore waits for them.")],
        [new(OuId, "OU=Sales," + Domain, "organizationalUnit", true, 6)], ["dc1.corp.example"], ["PDC emulator"], 3, 1, 1, 1, 2, 1, ["PC7"], 1, ["CN=New,OU=Sales," + Domain], 2, ["Anna → Staff"]);

    public AdAuthoritativeDialogTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers[$"api/restore-points/{PointId}"] = new RestorePointDto(
            PointId, Guid.NewGuid(), Guid.NewGuid(), "Domain controllers", Guid.NewGuid(), "vm-dc2", "dc2", DateTimeOffset.Parse("2026-12-20T22:00:00Z"), "Full", "Available",
            40L << 30, 4L << 30, [], [], 2, 4L << 30, "uefi", DomainController: true, AdDomain: "corp.example");
        _api.Answers["api/ad/explores"] = new List<AdExploreDto>
        {
            new(ExploreId, Guid.NewGuid(), PointId, "dc2", DateTimeOffset.Parse("2026-12-20T22:00:00Z"), "corp.example", "dc2.corp.example", @"CORP\admin", "Ready", null, 0, 0, null,
                new AdMountDto(Domain, "dc2.corp.example", true, 180, 180, null), DateTimeOffset.UtcNow, 30),
        };
        _api.Posts[$"api/ad/explores/{ExploreId}/search"] = new AdSearchPageDto(
            [new AdEntryDto(OuId, "OU=Sales," + Domain, null, "Sales", "organizationalUnit", "deleted", null, null, null, false, null, null)], null, 1);
        _api.Posts[$"api/ad/explores/{ExploreId}/restore/plan"] = new AdRestorePlanDto("dc2.corp.example", "corp.example", []);
        _api.Posts[Url + "/check"] = Possible;
        _api.Posts[Url] = new StartedDto(Guid.NewGuid());
    }

    [Fact]
    public void The_dialog_says_what_comes_back_and_what_it_means_and_starts_only_with_the_name_of_the_domain_controller()
    {
        TestAuth.SignedIn(Services);
        var (_, dialogs) = Open();

        foreach (var text in new[]
        {
            "with everything below it (6 objects)", "3 user(s), 1 group(s), 1 computer(s)", "2 user(s) sign in with their old password again", "1 computer(s) lose their trust with the domain",
            "PC7", "CN=New,OU=Sales", "Anna → Staff and 1 more", "PDC emulator", "There is no undo", "The restore waits for them.",
        })
        {
            Assert.Contains(text, dialogs.Markup, StringComparison.Ordinal);
        }

        Assert.True(Start(dialogs).HasAttribute("disabled"));
        Confirm(dialogs, "corp.example");
        Assert.True(Start(dialogs).HasAttribute("disabled"));
        Confirm(dialogs, "DC2");
        Assert.False(Start(dialogs).HasAttribute("disabled"));
        Start(dialogs).Click();

        dialogs.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST {Url} ", StringComparison.Ordinal)));
        var body = JsonNode.Parse(_api.Changes.Single(c => c.StartsWith($"POST {Url} ", StringComparison.Ordinal)).Split(' ', 3)[2])!;
        Assert.Equal(OuId, body["objects"]!.AsArray().Single()!.GetValue<Guid>());
        Assert.Equal("DC2", body["confirmHost"]!.GetValue<string>());
    }

    [Fact]
    public void A_refused_check_says_what_to_do_and_leaves_no_way_to_start()
    {
        TestAuth.SignedIn(Services);
        _api.Posts[Url + "/check"] = Possible with { Possible = false, Checks = [new("replication", "Replication", "refused", "dc1 could not get the domain.", "Repair the replication first.")] };
        var (_, dialogs) = Open();

        Assert.Contains("Not possible", dialogs.Markup, StringComparison.Ordinal);
        Assert.Contains("Repair the replication first.", dialogs.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Risks and limits", dialogs.Markup, StringComparison.Ordinal);
        Assert.Empty(dialogs.FindAll("input[type=text]"));
        Assert.True(Start(dialogs).HasAttribute("disabled"));
    }

    [Fact]
    public void The_only_domain_controller_is_refused_with_the_reason_and_the_other_ways()
    {
        TestAuth.SignedIn(Services);
        _api.Posts[Url + "/check"] = Possible with { Possible = false, OnlyDc = true, Partners = [], Checks = [new("partners", "Other domain controllers", "refused", "Only one.", "Use the ordinary restore.")] };
        var (cut, dialogs) = Open();

        Assert.Contains("is the only domain controller of this domain", dialogs.Markup, StringComparison.Ordinal);
        Assert.Contains("computer created or changed since the backup would be lost", System.Text.RegularExpressions.Regex.Replace(dialogs.Markup, @"\s+", " "), StringComparison.Ordinal);
        Assert.NotNull(dialogs.Find($"a[href='restore/{PointId}']"));
        dialogs.FindAll(".ad-only-dc .mud-link").Single(l => l.TextContent.Contains("ordinary way", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_restore_operator_sees_that_the_action_needs_an_administrator()
    {
        TestAuth.SignedIn(Services, UserRoles.RestoreOperator);
        Render<MudPopoverProvider>();
        var cut = Render<AdExplorer>(p => p.Add(e => e.RestorePointId, PointId));

        cut.WaitForAssertion(() => Assert.NotNull(Button(cut, "Restore authoritatively…").Closest(".role-gate")));
        Assert.Null(cut.FindAll("button").Single(b => b.TextContent.Trim() == "Restore…").Closest(".role-gate"));
    }

    private (IRenderedComponent<AdExplorer> Page, IRenderedComponent<MudDialogProvider> Dialogs) Open()
    {
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        var cut = Render<AdExplorer>(p => p.Add(e => e.RestorePointId, PointId));
        cut.WaitForAssertion(() => cut.FindAll("tr").First(r => r.QuerySelector("td") is not null && r.TextContent.Contains("Sales", StringComparison.Ordinal))
            .QuerySelector("input[type=checkbox]")!.Change(true));
        Button(cut, "Restore authoritatively…").Click();
        dialogs.WaitForAssertion(() => Assert.Contains("Can this be done?", dialogs.Markup, StringComparison.Ordinal));
        return (cut, dialogs);
    }

    private static void Confirm(IRenderedComponent<MudDialogProvider> dialogs, string text) => dialogs.Find("input[type=text]").Input(text);

    private static AngleSharp.Dom.IElement Start(IRenderedComponent<MudDialogProvider> dialogs) => Button(dialogs, "Restore authoritatively");

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> cut, string text) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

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
