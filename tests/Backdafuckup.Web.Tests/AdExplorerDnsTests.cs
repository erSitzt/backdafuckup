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

/// <summary>The AD explorer's DNS tab: zones by partition, settings and records with their default ticks, and what a restore sends (spec 2026-12-21-0935).</summary>
public sealed class AdExplorerDnsTests : BunitContext
{
    private static readonly Guid PointId = Guid.Parse("01a2d000-0000-7000-8000-000000000001");
    private static readonly Guid ExploreId = Guid.Parse("01a2d000-0000-7000-8000-000000000002");
    private static readonly Guid ZoneId = Guid.Parse("01a2d000-0000-7000-8000-0000000000a1");
    private static readonly Guid DeletedZoneId = Guid.Parse("01a2d000-0000-7000-8000-0000000000a2");
    private static readonly Guid ForestZoneId = Guid.Parse("01a2d000-0000-7000-8000-0000000000a3");
    private static readonly Guid HintsId = Guid.Parse("01a2d000-0000-7000-8000-0000000000a4");
    private const string Domain = "DC=corp,DC=example";
    private readonly FakeApi _api = new();
    private IRenderedComponent<MudDialogProvider>? _dialogs;

    public AdExplorerDnsTests()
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
        _api.Answers[$"api/ad/explores/{ExploreId}/dns/zones"] = new List<AdDnsZoneDto>
        {
            Zone(ZoneId, "corp.example", "domain", "changed"),
            Zone(DeletedZoneId, "old.example", "domain", "deleted"),
            Zone(ForestZoneId, "_msdcs.corp.example", "forest", "unchanged"),
            Zone(HintsId, "RootDNSServers", "legacy", "unchanged") with { RootHints = true },
        };
        _api.Answers[$"api/ad/explores/{ExploreId}/dns/zones/{ZoneId}"] = new AdDnsZoneViewDto(Zone(ZoneId, "corp.example", "domain", "changed"),
        [
            new(0x02, "Dynamic updates", "secure only", "nonsecure and secure", true),
            new(0x40, "Aging", "on", "on", false),
        ]);
        _api.Answers[$"api/ad/explores/{ExploreId}/dns/zones/{DeletedZoneId}"] = new AdDnsZoneViewDto(Zone(DeletedZoneId, "old.example", "domain", "deleted"),
            [new(0x02, "Dynamic updates", "secure only", null, true)]);
        _api.Posts[$"api/ad/explores/{ExploreId}/dns/zones/{ZoneId}/names"] = new AdDnsNamesPageDto(
        [
            new("web01", Guid.NewGuid(), "changed", false, $"DC=web01,DC=corp.example,CN=MicrosoftDNS,DC=DomainDnsZones,{Domain}",
            [
                Record("1:c000020a", "192.0.2.10", "both"),
                Record("1:c000020b", "192.0.2.11", "backup"),
                Record("1:c0000263", "192.0.2.99", "live"),
            ]),
            new("mail", Guid.NewGuid(), "deleted", true, null, [Record("1:c0000219", "192.0.2.25", "backup")]),
        ], null, 2);
        _api.Posts[$"api/ad/explores/{ExploreId}/restore/plan"] = new AdRestorePlanDto("dc1.corp.example", "corp.example",
        [
            new(ZoneId, $"DC=corp.example,CN=MicrosoftDNS,DC=DomainDnsZones,{Domain}", "dnsZone", "changed", "modify", "planned", null, null, null,
                [new("Modify", "DC=corp.example", "Dynamic updates: nonsecure and secure → secure only", false)], []),
        ]);
    }

    [Fact]
    public void Zones_are_grouped_by_partition_and_a_restore_sends_the_ticked_settings_and_records()
    {
        TestAuth.SignedIn(Services);
        var cut = Open();

        Assert.Contains("Domain (DomainDnsZones)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Forest (ForestDnsZones)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Legacy (CN=System of the domain)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("root hints", cut.Markup, StringComparison.Ordinal);

        // The first zone shows: only a changed setting can be ticked.
        Assert.NotNull(SettingBox(cut, "Dynamic updates"));
        Assert.Null(SettingBox(cut, "Aging"));

        // By default the backup's missing record is ticked, a live-only one is not, and an equal one has no box.
        Assert.True(RecordBox(cut, "192.0.2.11")!.HasAttribute("checked"));
        Assert.False(RecordBox(cut, "192.0.2.99")!.HasAttribute("checked"));
        Assert.Null(RecordBox(cut, "192.0.2.10"));
        Assert.Contains("tombstoned by the DNS server", cut.Markup, StringComparison.Ordinal);
        Assert.True(RestoreButton(cut).HasAttribute("disabled"));

        // A setting and the live-only record (which chooses its name) are ticked.
        SettingBox(cut, "Dynamic updates")!.Change(true);
        RecordBox(cut, "192.0.2.99")!.Change(true);
        Assert.Equal("Restore… (2)", RestoreButton(cut).TextContent.Trim());
        RestoreButton(cut).Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        var dns = Body("restore/plan")["dns"]!.AsArray().Single()!;
        Assert.Equal(ZoneId, dns["zone"]!.GetValue<Guid>());
        Assert.False(dns["restore"]!.GetValue<bool>());
        Assert.Equal([0x02u], dns["settings"]!.AsArray().Select(s => s!.GetValue<uint>()));
        var name = dns["names"]!.AsArray().Single()!;
        Assert.Equal("web01", name["name"]!.GetValue<string>());
        Assert.Equal(["1:c000020b"], name["add"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(["1:c0000263"], name["remove"]!.AsArray().Select(k => k!.GetValue<string>()));
        var dialogs = _dialogs!;
        dialogs.WaitForAssertion(() => Assert.Contains("Dynamic updates: nonsecure and secure → secure only", dialogs.Markup, StringComparison.Ordinal));
    }

    [Fact]
    public void A_deleted_zone_is_restored_whole()
    {
        TestAuth.SignedIn(Services);
        var cut = Open();

        cut.FindAll("tr").First(r => r.TextContent.Contains("old.example", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.Contains("The zone is deleted in the live directory.", cut.Markup, StringComparison.Ordinal));
        Assert.Null(SettingBox(cut, "Dynamic updates"));
        Assert.DoesNotContain("Search the zone", cut.Markup, StringComparison.Ordinal);
        Assert.False(RestoreButton(cut).HasAttribute("disabled"));
        RestoreButton(cut).Click();

        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"POST api/ad/explores/{ExploreId}/restore/plan ", StringComparison.Ordinal)));
        var dns = Body("restore/plan")["dns"]!.AsArray().Single()!;
        Assert.Equal(DeletedZoneId, dns["zone"]!.GetValue<Guid>());
        Assert.True(dns["restore"]!.GetValue<bool>());
    }

    [Fact]
    public void A_read_only_user_sees_the_zones_but_cannot_restore()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var cut = Open();

        Assert.Contains("192.0.2.11", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Restore operator", RestoreButton(cut).Closest(".role-gate")!.GetAttribute("title"), StringComparison.Ordinal);
        Assert.NotNull(RestoreButton(cut).Closest("[inert]"));
    }

    [Fact]
    public void A_backup_without_zones_says_so()
    {
        TestAuth.SignedIn(Services);
        _api.Answers[$"api/ad/explores/{ExploreId}/dns/zones"] = new List<AdDnsZoneDto>();
        Render<MudPopoverProvider>();
        Render<MudDialogProvider>();
        var cut = Render<AdExplorer>(p => p.Add(e => e.RestorePointId, PointId));
        cut.WaitForAssertion(() => cut.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "DNS").Click());

        cut.WaitForAssertion(() => Assert.Contains("No DNS zones in the backup.", cut.Markup, StringComparison.Ordinal));
    }

    private IRenderedComponent<AdExplorer> Open()
    {
        Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
        var cut = Render<AdExplorer>(p => p.Add(e => e.RestorePointId, PointId));
        cut.WaitForAssertion(() => cut.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "DNS").Click());
        cut.WaitForAssertion(() => Assert.Contains("192.0.2.11", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    private JsonNode Body(string endpoint) =>
        JsonNode.Parse(_api.Changes.Last(c => c.StartsWith($"POST api/ad/explores/{ExploreId}/{endpoint} ", StringComparison.Ordinal)).Split(' ', 3)[2])!;

    private static AngleSharp.Dom.IElement RestoreButton(IRenderedComponent<AdExplorer> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Restore…", StringComparison.Ordinal));

    private static AngleSharp.Dom.IElement? SettingBox(IRenderedComponent<AdExplorer> cut, string setting) =>
        cut.FindAll("tr").Single(r => r.Children.Length == 4 && r.Children[1].TextContent.Trim() == setting).QuerySelector("input[type=checkbox]");

    private static AngleSharp.Dom.IElement? RecordBox(IRenderedComponent<AdExplorer> cut, string data) =>
        cut.FindAll(".dns-record").Single(r => r.TextContent.Contains(data, StringComparison.Ordinal)).QuerySelector("input[type=checkbox]");

    private static AdDnsZoneDto Zone(Guid id, string name, string partition, string state) => new(
        id, name, $"DC={name},CN=MicrosoftDNS,{(partition == "legacy" ? "CN=System," + Domain : partition == "forest" ? "DC=ForestDnsZones," + Domain : "DC=DomainDnsZones," + Domain)}",
        partition == "legacy" ? Domain : partition == "forest" ? "DC=ForestDnsZones," + Domain : "DC=DomainDnsZones," + Domain, partition, false, state,
        state == "deleted" ? null : $"DC={name},CN=MicrosoftDNS,DC=DomainDnsZones,{Domain}", null, null);

    private static AdDnsRecordDto Record(string key, string data, string where) => new(
        key, "A", data, where,
        where == "live" ? null : 3600, where == "live" ? null : false, null,
        where == "backup" ? null : 1200, where == "backup" ? null : false, null, false);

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
