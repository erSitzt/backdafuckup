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

/// <summary>The AD explorer's permissions: the section of the object dialog, the search state, and what a restore sends (spec 2026-12-21-1500).</summary>
public sealed class AdExplorerPermissionTests : BunitContext
{
    private static readonly Guid PointId = Guid.Parse("01a2e000-0000-7000-8000-000000000011");
    private static readonly Guid ExploreId = Guid.Parse("01a2e000-0000-7000-8000-000000000012");
    private static readonly Guid OuId = Guid.Parse("01a2e000-0000-7000-8000-0000000000d1");
    private const string Domain = "DC=corp,DC=example";
    private const string Ou = "OU=Delegated,OU=Lab," + Domain;
    private readonly FakeApi _api = new();

    public AdExplorerPermissionTests()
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
        _api.Posts[$"api/ad/explores/{ExploreId}/search"] = new AdSearchPageDto(
            [new AdEntryDto(OuId, Ou, Ou, "Delegated", "organizationalUnit", "unchanged", null, null, "Help desk", true, null, null, PermissionsChanged: true)], null, 1);
        _api.Answers[$"api/ad/explores/{ExploreId}/objects/{OuId}"] = Object(new AdPermissionsDto("Domain Admins", "LabGroupB", true, false, false,
            [
                new("ka", "backup", false, "LabGroupA", "S-1-5-21-1-2-3-1101", "allow", "Reset Password", "Descendant user objects"),
                new("kd", "both", false, "Domain Admins", "S-1-5-21-1-2-3-512", "allow", "Full control", "This object only"),
                new("kb", "live", false, "LabGroupB", "S-1-5-21-1-2-3-1102", "allow", "Read", "This object only"),
                new("ku", "both", true, "Authenticated Users", "S-1-5-11", "allow", "Read", "This object only"),
            ],
            [new("ke", "backup", false, "Everyone", "S-1-1-0", "audit success", "Write property", "Descendant user objects")],
            false, true, null));
        _api.Posts[$"api/ad/explores/{ExploreId}/restore/plan"] = new AdRestorePlanDto("dc1.corp.example", "corp.example", []);
    }

    [Fact]
    public void The_object_dialog_compares_the_permissions_and_a_restore_sends_the_ticked_entries()
    {
        TestAuth.SignedIn(Services);
        var (cut, dialogs) = Open();

        Row(cut, "Delegated").Click();

        dialogs.WaitForAssertion(() => Assert.Contains("Inherits from the parent", dialogs.Markup, StringComparison.Ordinal));
        Assert.Contains("Live: LabGroupB", Row(dialogs, "Owner").TextContent, StringComparison.Ordinal);
        Assert.Contains("only in the backup", Row(dialogs, "Reset Password").TextContent, StringComparison.Ordinal);
        Assert.Contains("only live", Row(dialogs, "LabGroupB", "Read").TextContent, StringComparison.Ordinal);
        Assert.Contains("inherited", Row(dialogs, "Authenticated Users").TextContent, StringComparison.Ordinal);
        Assert.Null(Row(dialogs, "Authenticated Users").QuerySelector("input[type=checkbox]"));
        Assert.Null(Row(dialogs, "Full control").QuerySelector("input[type=checkbox]"));

        // Backup-only entries are ticked; the live-only one, the owner and the protection are not.
        Assert.True(Row(dialogs, "Reset Password").QuerySelector("input[type=checkbox]")!.HasAttribute("checked"));
        Assert.False(Row(dialogs, "LabGroupB", "Read").QuerySelector("input[type=checkbox]")!.HasAttribute("checked"));
        Row(dialogs, "LabGroupB", "Read").QuerySelector("input[type=checkbox]")!.Change(true);
        Row(dialogs, "Owner").QuerySelector("input[type=checkbox]")!.Change(true);
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Restore…").Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        var o = Body()["objects"]!.AsArray().Single()!;
        Assert.Empty(o["attributes"]!.AsArray());
        var permissions = o["permissions"]!;
        Assert.Equal(["ka"], Keys(permissions, "add"));
        Assert.Equal(["kb"], Keys(permissions, "remove"));
        Assert.Equal(["ke"], Keys(permissions, "auditAdd"));
        Assert.True(permissions["owner"]!.GetValue<bool>());
        Assert.False(permissions["protection"]!.GetValue<bool>());
    }

    [Fact]
    public void Objects_whose_permissions_differ_are_marked_and_a_restore_of_several_takes_the_backups()
    {
        TestAuth.SignedIn(Services);
        var (cut, _) = Open();

        Assert.Contains("permissions", Row(cut, "Delegated").TextContent, StringComparison.Ordinal);
        Row(cut, "Delegated").QuerySelector("input[type=checkbox]")!.Change(true);
        cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Restore…", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        Assert.True(Body()["objects"]!.AsArray().Single()!["permissions"]!["all"]!.GetValue<bool>());
    }

    [Fact]
    public void Without_permissions_from_the_agent_the_dialog_says_so_and_nothing_can_be_restored()
    {
        TestAuth.SignedIn(Services);
        _api.Answers[$"api/ad/explores/{ExploreId}/objects/{OuId}"] = Object(null);
        var (cut, dialogs) = Open();

        Row(cut, "Delegated").Click();

        dialogs.WaitForAssertion(() => Assert.Contains("The permissions could not be read", dialogs.Markup, StringComparison.Ordinal));
        Assert.True(dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Restore…").HasAttribute("disabled"));
    }

    private static AdObjectDto Object(AdPermissionsDto? permissions) => new(
        OuId, Ou, Ou, "organizationalUnit", "unchanged", null, "OU=Lab," + Domain, "OU=Lab," + Domain,
        [new AdAttributeDto("description", "2.5.5.12", [new("Help desk", null)], [new("Help desk", null)], false, true, null, false)], [], [], permissions);

    private (IRenderedComponent<AdExplorer> Page, IRenderedComponent<MudDialogProvider> Dialogs) Open()
    {
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        var cut = Render<AdExplorer>(p => p.Add(e => e.RestorePointId, PointId));
        cut.WaitForAssertion(() => Assert.Contains("Delegated", cut.Markup, StringComparison.Ordinal));
        return (cut, dialogs);
    }

    private static string[] Keys(JsonNode permissions, string name) => [.. permissions[name]!.AsArray().Select(k => k!.GetValue<string>())];

    private JsonNode Body() =>
        JsonNode.Parse(_api.Changes.Last(c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)).Split(' ', 3)[2])!;

    private static AngleSharp.Dom.IElement Row<T>(IRenderedComponent<T> cut, params string[] texts) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("tr").First(r => r.QuerySelector("td") is not null && texts.All(t => r.TextContent.Contains(t, StringComparison.Ordinal)));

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
