using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// A repository's page (spec 2026-12-15-1848): its space, facts and contents per job and object, links to the Backups page
/// filtered to them, and deleting whole backups after a preview.
/// </summary>
public sealed class RepositoryDetailPageTests : BunitContext
{
    private static readonly Guid RepositoryId = Guid.NewGuid();
    private static readonly Guid JobId = Guid.NewGuid();
    private static readonly Guid SessionId = Guid.NewGuid();
    private readonly FakeApi _api = new();

    public RepositoryDetailPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers["api/proxies"] = new List<ProxyDto>();
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            new(RepositoryId, "Local", "LocalDirectory", "/srv/backup", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 4L << 40, 1L << 40, 4, 4L << 30, null, 2, 64L << 20),
        };
        var now = DateTimeOffset.UtcNow;
        RepositoryContentObjectDto Item(string id, string name, int points, int sql, long stored) =>
            new(id, null, name, RestorePointObjectKinds.Vm, points, sql, stored, points * (1L << 30), now.AddDays(-2), now, []);
        _api.Answers[$"api/repositories/{RepositoryId}/contents"] = new RepositoryContentsDto(RepositoryId, "Local", 4, 3, 1, 4L << 20, 4L << 30, 0,
            new RepositoryMaintenanceDto(SessionId, "Maintenance Local", "Succeeded", now.AddHours(-1), now.AddHours(-1), "12 unreferenced chunk(s) removed, 12.0 MB freed."),
            [
                new(RepositoryContentGroupKinds.Job, JobId, null, "Nightly", true, 3, 1, 3L << 20, 3L << 30, now.AddDays(-2), now,
                    [Item("vm-a", "app01", 2, 1, 2L << 20), Item("vm-b", "app02", 1, 0, 1L << 20)]),
                new(RepositoryContentGroupKinds.None, null, null, "Without job", false, 1, 0, 1L << 20, 1L << 30, now.AddDays(-9), now.AddDays(-9),
                    [Item("vm-c", "app03", 1, 0, 1L << 20)]),
            ]);
    }

    [Fact]
    public void The_page_shows_space_facts_and_the_contents_per_job_with_links_to_the_filtered_backups()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var menus = Render<MudPopoverProvider>();
        var cut = Render<RepositoryDetail>(p => p.Add(x => x.Id, RepositoryId));
        cut.WaitForAssertion(() => Assert.Contains("app03", cut.Markup, StringComparison.Ordinal));

        Assert.Contains($"{Fmt.Bytes(1L << 40)} free", cut.Markup, StringComparison.Ordinal);
        Assert.Contains($"{1024.0:0.0}×", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("/srv/backup", cut.Find("[data-testid='repository-facts']").TextContent, StringComparison.Ordinal);
        Assert.Contains("12 unreferenced chunk(s) removed", cut.Find("[data-testid='last-maintenance']").TextContent, StringComparison.Ordinal);

        // Groups with their objects; the share is of what the repository's backups stored.
        string[] Rows(string css) => [.. cut.FindAll($"tr.{css} td:first-child").Select(td => System.Text.RegularExpressions.Regex.Replace(td.TextContent.Trim(), @"\s+", " "))];
        Assert.Equal(["Nightly backup job · 2 object(s)", "Without job restore points of deleted jobs · 1 object(s)"], Rows("repo-contents-group"));
        Assert.Equal(["app01", "app02", "app03"], Rows("repo-contents-object"));
        Assert.Equal(["3 + 1 SQL", "2 + 1 SQL", "1", "1", "1"], cut.FindAll(".repo-contents tbody tr td:nth-child(2)").Select(td => td.TextContent.Trim()));
        Assert.Contains(Fmt.Percent(0.75), cut.FindAll("tr.repo-contents-group")[0].TextContent, StringComparison.Ordinal);

        // A group folds up.
        cut.Find("tr.repo-contents-group button").Click();
        Assert.Equal(["app03"], Rows("repo-contents-object"));

        // Show in Backups: filtered to the repository and the job (or "without job") and the object.
        cut.Find("button[aria-label='Actions for app03 in Without job']").Click();
        menus.WaitForAssertion(() => Assert.Contains("Show in Backups", menus.Markup, StringComparison.Ordinal));
        Assert.Equal($"/backups?repo={RepositoryId}&job={Guid.Empty}&q=app03", menus.FindAll(".mud-menu-item").Single(i => i.TextContent.Contains("Show in Backups", StringComparison.Ordinal)).GetAttribute("href"));
        cut.Find("button[aria-label='Actions for Nightly']").Click();
        menus.WaitForAssertion(() => Assert.Contains($"job={JobId}", menus.Markup, StringComparison.Ordinal));

        // A reader may not delete, nor start either maintenance action: they are disabled and name the role they need.
        var delete = menus.FindAll(".mud-menu-item").Last(i => i.TextContent.Contains("Delete from disk", StringComparison.Ordinal));
        Assert.True(delete.ClassList.Contains("mud-menu-item-disabled") || delete.HasAttribute("disabled") || delete.GetAttribute("aria-disabled") == "true");
        Assert.Equal(["Import missing restore points", "Remove unreferenced data now"], cut.FindAll(".role-gate[aria-disabled='true']").Select(g => g.TextContent.Trim()));
    }

    [Fact]
    public void Deleting_a_jobs_backups_shows_the_preview_with_what_stays_and_starts_with_the_previewed_count()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        _api.Answers[$"api/repositories/{RepositoryId}/delete-backups/preview"] = new DeleteBackupsPreviewDto(2, 3L << 20,
            [new SkippedRestorePointDto(Guid.NewGuid(), "app01", DateTimeOffset.UtcNow.AddDays(-1), "Immutable until 2026-12-20 10:00 UTC (S3 Object Lock of its repository).")]);
        _api.Answers[$"api/repositories/{RepositoryId}/delete-backups"] = new DeleteBackupsStartedDto([SessionId], 2);
        var menus = Render<MudPopoverProvider>();
        var cut = Render<RepositoryDetail>(p => p.Add(x => x.Id, RepositoryId));
        cut.WaitForAssertion(() => Assert.Contains("app03", cut.Markup, StringComparison.Ordinal));

        cut.Find("button[aria-label='Actions for Nightly']").Click();
        menus.WaitForAssertion(() => Assert.Contains("Delete from disk", menus.Markup, StringComparison.Ordinal));
        menus.FindAll(".mud-menu-item").Single(i => i.TextContent.Contains("Delete from disk", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.Contains($"2 restore point(s), ≈ {Fmt.Bytes(3L << 20)} stored.", cut.Find("[data-testid='delete-backups-count']").TextContent, StringComparison.Ordinal));
        Assert.Contains("Delete from disk: the backups of Nightly", cut.Find("[data-testid='delete-backups']").TextContent, StringComparison.Ordinal);
        Assert.Contains("Immutable until", cut.Find("[data-testid='delete-backups-kept']").TextContent, StringComparison.Ordinal);
        Assert.Contains("Its 1 SQL Server backup(s) stay: they follow the SQL retention of the job.", cut.Find("[data-testid='delete-backups-sql-stay']").TextContent, StringComparison.Ordinal);
        Assert.Equal(new DeleteBackupsDto(JobId: JobId), _api.Posted.Single().Body);

        var loads = _api.Loads;
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Delete 2 restore point(s)").Click();
        cut.WaitForAssertion(() => Assert.Contains("2 restore point(s) are being deleted", cut.Find("[data-testid='delete-backups-started']").TextContent, StringComparison.Ordinal));
        Assert.Equal(("delete-backups", new DeleteBackupsDto(JobId: JobId, ExpectedCount: 2, ExpectedSqlBackups: 0)), (_api.Posted[^1].Path.Split('/')[^1], _api.Posted[^1].Body));
        Assert.Equal($"/sessions/{SessionId}", cut.Find("[data-testid='delete-backups-started'] a").GetAttribute("href"));
        Assert.True(_api.Loads > loads, "The contents were not loaded again.");
    }

    [Fact]
    public void Deleting_the_backups_without_a_job_takes_their_sql_server_backups_too()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        _api.Answers[$"api/repositories/{RepositoryId}/delete-backups/preview"] = new DeleteBackupsPreviewDto(1, 5L << 20,
            [new SkippedRestorePointDto(Guid.NewGuid(), "app03 (MSSQLSERVER)", DateTimeOffset.UtcNow.AddDays(-1), "Immutable until 2026-12-20 10:00 UTC (S3 Object Lock of its repository).", SqlBackup: true)],
            SqlBackups: 2);
        _api.Answers[$"api/repositories/{RepositoryId}/delete-backups"] = new DeleteBackupsStartedDto([SessionId], 1, 2);
        var menus = Render<MudPopoverProvider>();
        var cut = Render<RepositoryDetail>(p => p.Add(x => x.Id, RepositoryId));
        cut.WaitForAssertion(() => Assert.Contains("app03", cut.Markup, StringComparison.Ordinal));

        cut.Find("button[aria-label='Actions for Without job']").Click();
        menus.WaitForAssertion(() => Assert.Contains("Delete from disk", menus.Markup, StringComparison.Ordinal));
        menus.FindAll(".mud-menu-item").Single(i => i.TextContent.Contains("Delete from disk", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.Contains(
            $"1 restore point(s) and 2 SQL Server backup(s), ≈ {Fmt.Bytes(5L << 20)} stored.", cut.Find("[data-testid='delete-backups-count']").TextContent, StringComparison.Ordinal));
        Assert.Contains("Delete from disk: the backups without a job", cut.Find("[data-testid='delete-backups']").TextContent, StringComparison.Ordinal);
        Assert.Contains("app03 (MSSQLSERVER) · SQL Server backup", cut.Find("[data-testid='delete-backups-kept']").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("[data-testid='delete-backups-sql-stay']"));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Delete 1 restore point(s) and 2 SQL Server backup(s)").Click();
        cut.WaitForAssertion(() => Assert.Contains(
            "1 restore point(s) and 2 SQL Server backup(s) are being deleted", cut.Find("[data-testid='delete-backups-started']").TextContent, StringComparison.Ordinal));
        Assert.Equal(new DeleteBackupsDto(WithoutJob: true, ExpectedCount: 1, ExpectedSqlBackups: 2), _api.Posted[^1].Body);
    }

    [Fact]
    public void An_extent_leads_to_its_scale_out_repository_whose_page_has_the_contents_tab()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var scaleOut = Guid.NewGuid();
        var extent = Guid.NewGuid();
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            new(scaleOut, "Archive", "ScaleOut", string.Empty, Guid.NewGuid(), 1 << 20, 3, 4, "Online", 40L << 40, 20L << 40, 1, 1L << 30, null, 2, 64L << 20, Chains: 1, Extents: 1),
            new(extent, "ext-1", "LocalDirectory", "/srv/ext1", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 20L << 40, 10L << 40, 1, 1L << 30, null, 2, 64L << 20, ScaleOutId: scaleOut, ExtentState: "Active"),
        };
        _api.Answers[$"api/repositories/{scaleOut}/chains"] = new ChainPageDto([], 0);
        _api.Answers[$"api/repositories/{scaleOut}/contents"] = new RepositoryContentsDto(scaleOut, "Archive", 1, 1, 0, 1L << 20, 1L << 30, 0, null,
            [new(RepositoryContentGroupKinds.Job, JobId, null, "Nightly", true, 1, 0, 1L << 20, 1L << 30, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                [new("vm-a", null, "app01", RestorePointObjectKinds.Vm, 1, 0, 1L << 20, 1L << 30, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, ["ext-1"])])]);
        Render<MudPopoverProvider>();
        var navigation = Services.GetRequiredService<NavigationManager>();

        var cut = Render<RepositoryDetail>(p => p.Add(x => x.Id, extent));
        cut.WaitForAssertion(() => Assert.EndsWith($"/infrastructure/repositories/{scaleOut}", navigation.Uri, StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.Id, scaleOut));
        cut.WaitForAssertion(() => Assert.Contains("Contents (1)", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("on ext-1", cut.Find("tr.repo-contents-object").TextContent, StringComparison.Ordinal);
        Assert.Contains("Extents (1)", cut.Markup, StringComparison.Ordinal);
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<(string Path, DeleteBackupsDto Body)> Posted { get; } = [];

        public int Loads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (request.Method == HttpMethod.Post && path.Contains("/delete-backups", StringComparison.Ordinal))
            {
                Posted.Add((path, (await request.Content!.ReadFromJsonAsync<DeleteBackupsDto>(cancellationToken))!));
            }
            else if (path.EndsWith("/contents", StringComparison.Ordinal))
            {
                Loads++;
            }

            return Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
