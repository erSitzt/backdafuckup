using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// Repositories on S3-compatible object storage in the console (spec 2026-11-27-0924): the list marks them and says that
/// their data lies at the provider unencrypted; adding one tests the bucket, shows the endpoint's certificate and pins
/// its key with one click.
/// </summary>
public sealed class RepositoriesPageTests : BunitContext
{
    private const string Key = "4f1a0c2b9d8e7f6a5b4c3d2e1f0a9b8c7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a";
    private readonly FakeApi _api = new();

    public RepositoriesPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers["api/proxies"] = new List<ProxyDto>();
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            new(Guid.NewGuid(), "Offsite", "ObjectStore", "s3://backups/site1", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 0, null, 12, 48L << 30, null, 2, 64L << 20,
                ObjectStore: new ObjectStoreInfoDto("https://s3.example.test", "eu-central-1", "backups", "site1", true, true, "SystemCa", [], "AKIDEXAMPLE", null, 90, 50)),
        };
    }

    [Fact]
    public void A_repository_on_object_storage_is_marked_and_its_certificate_is_pinned_with_one_click()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Repositories>();
        cut.WaitForAssertion(() => Assert.Contains("Offsite", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("unencrypted at the provider", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("no limit (object storage)", cut.Markup, StringComparison.Ordinal);

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add repository").Click();
        var radio = cut.FindAll("label").Single(l => l.TextContent.Contains("S3-compatible object storage", StringComparison.Ordinal));
        var target = radio.QuerySelectorAll("*").First(e => e.HasAttribute("blazor:onclick") || e.HasAttribute("blazor:onchange"));
        if (target.HasAttribute("blazor:onclick"))
        {
            target.Click();
        }
        else
        {
            target.Change(true);
        }
        cut.WaitForAssertion(() => Assert.Contains("Without encryption the provider stores your data as it is", cut.Markup, StringComparison.Ordinal));

        _api.Answers["api/repositories/object-store/probe"] = new ObjectStoreProbeDto(
            "Untrusted", "The certificate of nas.example.test:9000 (CN=nas) is not trusted by the system's certificate authorities. Pin its key to use it.",
            new CertificateDto("nas.example.test:9000", "CN=nas", "CN=nas", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), Key, "ab", false));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Test").Click();
        cut.WaitForAssertion(() => Assert.Contains(Key, cut.Markup, StringComparison.Ordinal));
        Assert.Equal("SystemCa", Assert.Single(_api.Probes).TrustMode);

        _api.Answers["api/repositories/object-store/probe"] = new ObjectStoreProbeDto("Empty", "s3://backups/site2 at https://nas.example.test:9000 is empty and writable.", null);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Pin this key").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, _api.Probes.Count));
        Assert.Equal(("Pinned", Key), (_api.Probes[1].TrustMode, Assert.Single(_api.Probes[1].PinnedSpkiSha256)));
        cut.WaitForAssertion(() => Assert.Contains("is empty and writable", cut.Markup, StringComparison.Ordinal));
    }

    [Fact]
    public void Immutable_restore_points_are_chosen_with_a_mode_days_and_a_confirmation_and_the_test_says_when_the_bucket_cannot_keep_them()
    {
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            new(Guid.NewGuid(), "Locked", "ObjectStore", "s3://locked/site1", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 0, null, 12, 48L << 30, null, 3, 64L << 20,
                ObjectStore: new ObjectStoreInfoDto("https://s3.example.test", "eu-central-1", "locked", "site1", true, true, "SystemCa", [], "AKIDEXAMPLE", null, 0, 50)
                {
                    ObjectLockMode = "compliance", ImmutableDays = 30,
                }),
        };
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Repositories>();
        cut.WaitForAssertion(() => Assert.Contains("immutable 30 days (compliance)", cut.Find("[data-testid=repository-immutable]").TextContent, StringComparison.Ordinal));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add repository").Click();
        var radio = cut.FindAll("label").Single(l => l.TextContent.Contains("S3-compatible object storage", StringComparison.Ordinal));
        var target = radio.QuerySelectorAll("*").First(e => e.HasAttribute("blazor:onclick") || e.HasAttribute("blazor:onchange"));
        if (target.HasAttribute("blazor:onclick"))
        {
            target.Click();
        }
        else
        {
            target.Change(true);
        }

        cut.WaitForAssertion(() => Assert.Contains("Immutable restore points (S3 Object Lock)", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Lock mode", cut.Markup, StringComparison.Ordinal);
        cut.FindAll("label").Single(l => l.TextContent.Contains("Immutable restore points (S3 Object Lock)", StringComparison.Ordinal)).QuerySelector("input")!.Change(true);
        cut.WaitForAssertion(() => Assert.Contains("Lock mode", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("not even the provider's administrators", cut.Markup, StringComparison.Ordinal);

        _api.Answers["api/repositories/object-store/probe"] = new ObjectStoreProbeDto("Empty", "s3://plain/site2 is empty and writable.", null)
        {
            ObjectLockEnabled = false, VersioningEnabled = false, ClockSkewSeconds = 2,
            ObjectLockProblem = "The bucket has no S3 Object Lock; it can only be turned on when a bucket is made.",
        };
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Test").Click();
        cut.WaitForAssertion(() => Assert.Contains("not possible here", cut.Find("[data-testid=s3-probe-lock-problem]").TextContent, StringComparison.Ordinal));
        Assert.Contains("S3 Object Lock off · versioning off · default retention none · clock 2 s off", System.Text.RegularExpressions.Regex.Replace(cut.Find("[data-testid=s3-probe-lock]").TextContent, @"\s+", " "), StringComparison.Ordinal);
        var probe = Assert.Single(_api.Probes);
        Assert.Equal(("Compliance", 30, false), (probe.ObjectLockMode, probe.ImmutableDays, probe.ConfirmCompliance));
    }

    [Fact]
    public void A_repository_with_object_lock_is_rolled_back_only_after_a_preview_of_the_same_time()
    {
        var id = Guid.NewGuid();
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            new(id, "Locked", "ObjectStore", "s3://locked/site1", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 0, null, 12, 48L << 30, null, 3, 64L << 20,
                ObjectStore: new ObjectStoreInfoDto("https://s3.example.test", "eu-central-1", "locked", "site1", true, true, "SystemCa", [], "AKIDEXAMPLE", null, 0, 50)
                {
                    ObjectLockMode = "compliance", ImmutableDays = 30,
                }),
        };
        var to = new DateTimeOffset(new DateTime(2026, 12, 1, 10, 30, 0, DateTimeKind.Local));
        _api.Answers[$"api/repositories/{id}/object-store/rollback"] = new ObjectStoreRollbackDto(
            to, true, 120, 4, 0, 1, 3, 2, ["restore-points/evil.json"], "Rolling back to 2026-12-01 09:30:00 UTC would bring back 2 restore point(s).");
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        var menus = Render<MudPopoverProvider>();
        var cut = Render<Repositories>();
        cut.WaitForAssertion(() => Assert.Contains("Locked", cut.Markup, StringComparison.Ordinal));

        cut.Find("button[aria-label='Actions for Locked']").Click();
        menus.WaitForAssertion(() => Assert.Contains("Roll back…", menus.Markup, StringComparison.Ordinal));
        menus.FindAll(".mud-menu-item").Single(i => i.TextContent.Trim() == "Roll back…").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=rollback-panel]")));
        Assert.True(Button("Roll back", exact: true).HasAttribute("disabled"));

        cut.Find("input[type=datetime-local]").Change("2026-12-01T10:30");
        Button("Preview").Click();
        cut.WaitForAssertion(() => Assert.Contains("would bring back 2 restore point(s)", cut.Find("[data-testid=rollback-preview]").TextContent, StringComparison.Ordinal));
        Assert.Contains("restore-points/evil.json", cut.Find("[data-testid=rollback-preview]").TextContent, StringComparison.Ordinal);
        Assert.Equal((to, true), (Assert.Single(_api.Rollbacks).To, _api.Rollbacks[0].Preview));
        Assert.False(Button("Roll back", exact: true).HasAttribute("disabled"));

        // Another time: preview again first.
        cut.Find("input[type=datetime-local]").Change("2026-12-01T09:00");
        cut.WaitForAssertion(() => Assert.True(Button("Roll back", exact: true).HasAttribute("disabled")));

        AngleSharp.Dom.IElement Button(string text, bool exact = false) =>
            cut.Find("[data-testid=rollback-panel]").QuerySelectorAll("button").Single(b => exact ? b.TextContent.Trim() == text : b.TextContent.Contains(text, StringComparison.Ordinal));
    }

    [Fact]
    public void Each_kind_has_its_section_and_columns_and_the_filter_shows_a_kind_or_what_needs_a_look()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        var scaleOut = Guid.NewGuid();
        var proxy = Guid.NewGuid();
        RepositoryDto Directory(string name, string state, long total, long free, Guid? holder = null, int format = 2, Guid? scaleOutId = null, bool maintenance = false) =>
            new(Guid.NewGuid(), name, "LocalDirectory", $"/srv/{name}", Guid.NewGuid(), 1 << 20, 3, 4, state, total, free, 5, 10L << 30, null, format, 64L << 20,
                ScaleOutId: scaleOutId, Maintenance: maintenance, HostProxyId: holder);
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            Directory("primary", "Online", 12L << 40, 4L << 40),
            Directory("usb-rotate", "Offline", 4L << 40, 0),
            Directory("nas-repo", "Online", 8L << 40, 1L << 40, holder: proxy),
            Directory("win-repo", "Online", 4L << 40, 3L << 40, holder: proxy, format: 1),
            new(Guid.NewGuid(), "offsite-s3", "ObjectStore", "s3://offsite/site1", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 0, null, 12, 48L << 30, null, 2, 64L << 20,
                ObjectStore: new ObjectStoreInfoDto("https://s3.provider.example", "eu-central-1", "offsite", "site1", true, true, "SystemCa", [], "AKIDEXAMPLE", null, 90, 50)),
            new(scaleOut, "archive", "ScaleOut", string.Empty, Guid.NewGuid(), 1 << 20, 3, 4, "Online", 40L << 40, 20L << 40, 30, 1L << 40, null, 2, 64L << 20, Chains: 9, Extents: 2),
            Directory("ext-1", "Online", 20L << 40, 10L << 40, scaleOutId: scaleOut),
            Directory("ext-2", "Online", 20L << 40, 10L << 40, scaleOutId: scaleOut, maintenance: true),
        };
        Render<MudPopoverProvider>();
        var cut = Render<Repositories>();
        cut.WaitForAssertion(() => Assert.Contains("primary", cut.Markup, StringComparison.Ordinal));

        string[] Sections() => [.. cut.FindAll(".repo-section-head .mud-typography").Select(e => e.TextContent.Trim())];
        string[] Filters() => [.. cut.FindAll(".repo-filter").Select(e => System.Text.RegularExpressions.Regex.Replace(e.TextContent.Trim(), @"\s+", " "))];
        Assert.Equal(["On the backup server", "On backup proxies", "S3 object storage", "Scale-out"], Sections());
        Assert.Equal(["All 6", "On the server 2", "On proxies 2", "S3 1", "Scale-out 1", "Needs attention 4"], Filters());

        // Columns per kind: the proxy only where proxies hold them, endpoint and repacking only for S3, the extents under their scale-out.
        var heads = cut.FindAll(".repo-section").Select(s => string.Join("|", s.QuerySelectorAll("thead th").Select(th => th.TextContent.Trim()))).ToList();
        Assert.Equal("Name · path|State|Space|Restore points|Storage|Actions", heads[0]);
        Assert.Equal("Name · path|Proxy|State|Space|Restore points|Storage|Actions", heads[1]);
        Assert.Equal("Name · bucket|Endpoint|Reached by|State|Space|Restore points|Protection|Repacking|Actions", heads[2]);
        Assert.Contains("s3.provider.example", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("from 50 % unused", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(["ext-1", "ext-2"], cut.FindAll(".repo-section")[3].QuerySelectorAll("tbody tr td:first-child").Select(td => td.FirstChild!.TextContent.Trim()));

        // The tile names why: offline, nearly full, the old format, an extent in maintenance.
        var tile = cut.FindAll(".repo-tile-warn .cell-sub")[1].TextContent;
        Assert.Contains("usb-rotate: offline", tile, StringComparison.Ordinal);
        Assert.Contains("nas-repo: 88", tile, StringComparison.Ordinal);
        Assert.Contains("win-repo: one file per chunk", tile, StringComparison.Ordinal);
        Assert.Contains("archive: ext-2 in maintenance", tile, StringComparison.Ordinal);

        // Needs attention: only those rows; S3: only its section.
        cut.FindAll(".repo-filter").Single(b => b.TextContent.Contains("Needs attention", StringComparison.Ordinal)).Click();
        Assert.Equal(["On the backup server", "On backup proxies", "Scale-out"], Sections());
        Assert.DoesNotContain(">primary<", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("usb-rotate", cut.Markup, StringComparison.Ordinal);
        cut.FindAll(".repo-filter").Single(b => b.TextContent.Trim().StartsWith("S3", StringComparison.Ordinal)).Click();
        Assert.Equal(["S3 object storage"], Sections());
        Assert.Equal("true", cut.FindAll(".repo-filter").Single(b => b.TextContent.Trim().StartsWith("S3", StringComparison.Ordinal)).GetAttribute("aria-pressed"));
    }

    [Fact]
    public void The_restore_point_count_opens_the_backups_of_the_repository()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var primary = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var scaleOut = Guid.NewGuid();
        var extent = Guid.NewGuid();
        RepositoryDto Directory(Guid id, string name, int points, Guid? scaleOutId = null) =>
            new(id, name, "LocalDirectory", $"/srv/{name}", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 4L << 40, 2L << 40, points, 10L << 30, null, 2, 64L << 20, ScaleOutId: scaleOutId);
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            Directory(primary, "primary", 5),
            Directory(empty, "spare", 0),
            new(scaleOut, "archive", "ScaleOut", string.Empty, Guid.NewGuid(), 1 << 20, 3, 4, "Online", 40L << 40, 20L << 40, 30, 1L << 40, null, 2, 64L << 20, Chains: 9, Extents: 1),
            Directory(extent, "ext-1", 30, scaleOutId: scaleOut),
        };
        var menus = Render<MudPopoverProvider>();
        var cut = Render<Repositories>();
        cut.WaitForAssertion(() => Assert.Contains("primary", cut.Markup, StringComparison.Ordinal));

        // The count links to Backups filtered to the repository; a scale-out repository as a whole, not per extent.
        string[] Links() => [.. cut.FindAll("a[href^='/backups?repo=']").Select(a => a.GetAttribute("href")!)];
        Assert.Equal([$"/backups?repo={primary}", $"/backups?repo={scaleOut}"], Links());
        Assert.Contains("30 restore point(s)", cut.Find($"a[href='/backups?repo={scaleOut}']").TextContent, StringComparison.Ordinal);

        // The row menu has it too, for every repository but an extent.
        cut.Find("button[aria-label='Actions for spare']").Click();
        menus.WaitForAssertion(() => Assert.Contains("Backups in this repository", menus.Markup, StringComparison.Ordinal));
        Assert.Equal($"/backups?repo={empty}", menus.FindAll(".mud-menu-item").Single(i => i.TextContent.Contains("Backups in this repository", StringComparison.Ordinal)).GetAttribute("href"));
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<ObjectStoreRequestDto> Probes { get; } = [];

        public List<ObjectStoreRollbackRequestDto> Rollbacks { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (path == "api/repositories/object-store/probe")
            {
                Probes.Add((await request.Content!.ReadFromJsonAsync<ObjectStoreRequestDto>(cancellationToken))!);
            }
            else if (path.EndsWith("/object-store/rollback", StringComparison.Ordinal))
            {
                Rollbacks.Add((await request.Content!.ReadFromJsonAsync<ObjectStoreRollbackRequestDto>(cancellationToken))!);
            }

            return Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
