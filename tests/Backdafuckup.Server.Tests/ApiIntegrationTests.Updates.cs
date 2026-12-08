using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Hosting;
using Backdafuckup.Server.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Server.Tests;

/// <summary>The update check (spec 2026-12-08-1342-github-releases): it shows a newer release and installs nothing.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task The_update_check_shows_a_newer_release_to_every_user_and_only_administrators_change_or_force_it()
    {
        var admin = await SignedInClientAsync();
        _releases.Next = new PublishedRelease("0.9.0", "backdafuckup 0.9.0", DateTimeOffset.Parse("2026-12-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            "https://github.com/erSitzt/backdafuckup/releases/tag/v0.9.0", "## Changes\n\n- Known folders\n\n<script>alert(1)</script>");

        // The defaults; the test server is a development build, which does not look on its own.
        var settings = (await admin.GetFromJsonAsync<UpdateSettingsDto>("/api/settings/updates", Ct))!;
        Assert.Equal(new UpdateSettingsDto(true, "erSitzt/backdafuckup"), settings);
        var status = (await admin.GetFromJsonAsync<UpdateStatusDto>("/api/about/update", Ct))!;
        Assert.True(status.DevelopmentBuild);
        Assert.Null(status.LatestVersion);
        Assert.Equal(0, _releases.Calls);

        // "Check now": the newest release, its notes as HTML without the raw HTML; no update offered to a development build.
        status = await Read<UpdateStatusDto>(admin.PostAsync("/api/about/update/check", null, Ct));
        Assert.Equal(("0.9.0", "erSitzt/backdafuckup", false), (status.LatestVersion, _releases.LastRepository, status.UpdateAvailable));
        Assert.Contains("<h2", status.LatestNotesHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", status.LatestNotesHtml, StringComparison.Ordinal);
        Assert.NotNull(status.CheckedUtc);

        // Everyone signed in sees it; changing or forcing it is for administrators.
        var viewer = await ClientWithRoleAsync("upd-viewer", AppRoles.ReadOnly);
        Assert.Equal("0.9.0", (await viewer.GetFromJsonAsync<UpdateStatusDto>("/api/about/update", Ct))!.LatestVersion);
        var operatorClient = await ClientWithRoleAsync("upd-operator", AppRoles.Operator);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PostAsync("/api/about/update/check", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PutAsJsonAsync("/api/settings/updates", new UpdateSettingsDto(false, "erSitzt/backdafuckup"), Ct)).StatusCode);

        // A repository that is no owner/name is refused; another one drops the release found for the old one.
        using (var bad = await admin.PutAsJsonAsync("/api/settings/updates", new UpdateSettingsDto(true, "https://github.com/x"), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("give the GitHub repository as owner/name", await bad.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(new UpdateSettingsDto(false, "example/fork"), await Read<UpdateSettingsDto>(admin.PutAsJsonAsync("/api/settings/updates", new UpdateSettingsDto(false, " example/fork "), Ct)));
        status = (await admin.GetFromJsonAsync<UpdateStatusDto>("/api/about/update", Ct))!;
        Assert.Equal((false, "example/fork", (string?)null), (status.Enabled, status.Repository, status.LatestVersion));
        Assert.Equal(new UpdateSettingsDto(true, "erSitzt/backdafuckup"), await Read<UpdateSettingsDto>(admin.PutAsJsonAsync("/api/settings/updates", new UpdateSettingsDto(true, ""), Ct)));
    }

    [Fact]
    public async Task A_release_build_looks_every_six_hours_offers_only_newer_releases_and_keeps_the_last_answer_when_a_check_fails()
    {
        _ = await SignedInClientAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-08T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var source = new FakeReleaseSource { Next = new PublishedRelease("0.3.0", "0.3.0", null, "https://github.com/erSitzt/backdafuckup/releases/tag/v0.3.0", null) };
        var check = new ReleaseCheck(_factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>(), source, new ProductInfo("0.3.0", "abc1234", null, Release: true), clock, NullLogger<ReleaseCheck>.Instance);

        // The same version: up to date.
        var status = await check.CheckAsync(force: false, Ct);
        Assert.Equal((1, "0.3.0", false, false), (source.Calls, status.LatestVersion, status.UpdateAvailable, status.DevelopmentBuild));

        // Within 6 hours nothing is asked; then a newer release is offered.
        source.Next = source.Next with { Version = "0.4.0" };
        clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(("0.3.0", 1), ((await check.CheckAsync(force: false, Ct)).LatestVersion, source.Calls));
        clock.Advance(TimeSpan.FromHours(1));
        status = await check.CheckAsync(force: false, Ct);
        Assert.Equal((2, "0.4.0", true), (source.Calls, status.LatestVersion, status.UpdateAvailable));

        // A failed check keeps the release found before and says why.
        source.Fails = new HttpRequestException("No such host is known. (api.github.com:443)");
        status = await check.CheckAsync(force: true, Ct);
        Assert.Equal(("0.4.0", true), (status.LatestVersion, status.UpdateAvailable));
        Assert.Equal("api.github.com cannot be reached: No such host is known. (api.github.com:443)", status.Error);

        // A certificate this server does not trust (a proxy that inspects HTTPS): the reason, not "see inner exception".
        source.Fails = new HttpRequestException("The SSL connection could not be established, see inner exception.",
            new System.Security.Authentication.AuthenticationException("The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot"));
        status = await check.CheckAsync(force: true, Ct);
        Assert.Equal("api.github.com cannot be reached: The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot " +
                     "If a proxy inspects HTTPS here, this server needs its root certificate among the trusted root certificates of the computer.", status.Error);

        // Switched off: no check of its own; "Check now" still asks.
        source.Fails = null;
        await check.SetSettingsAsync(new UpdateSettingsDto(false, ReleaseCheck.DefaultRepository), Ct);
        clock.Advance(TimeSpan.FromHours(7));
        var calls = source.Calls;
        await check.CheckAsync(force: false, Ct);
        Assert.Equal(calls, source.Calls);
        status = await check.CheckAsync(force: true, Ct);
        Assert.Equal((calls + 1, (string?)null), (source.Calls, status.Error));
        await check.SetSettingsAsync(new UpdateSettingsDto(true, ReleaseCheck.DefaultRepository), Ct);
    }

    [Fact]
    public async Task The_setup_learns_on_this_machine_which_sessions_and_instant_recoveries_a_restart_would_interrupt()
    {
        _ = await SignedInClientAsync();
        using var anonymous = _factory!.CreateClient();
        var idle = await anonymous.GetAsync(ServerBusy.Path, Ct);
        // The test server's requests come from no address (TestServer), which is not this machine: refused.
        Assert.Equal(HttpStatusCode.Forbidden, idle.StatusCode);

        var db = _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        Assert.Equal("sessions: 0\ninstant-recoveries: 0\n", await Describe());
        await using (var context = await db.CreateDbContextAsync(Ct))
        {
            var now = DateTimeOffset.UtcNow;
            SessionEntity Session(SessionKind kind, string name, SessionState state, int minutes) =>
                new() { Kind = kind, Name = name, TriggeredBy = "test", State = state, CreatedUtc = now.AddMinutes(minutes) };
            var instant = Session(SessionKind.InstantRecovery, "Instant recovery app01", SessionState.Running, 0);
            context.Sessions.AddRange(
                Session(SessionKind.Backup, "nightly\nsecond line", SessionState.Running, 1),
                Session(SessionKind.Backup, "weekly", SessionState.Queued, 2),
                Session(SessionKind.Backup, "done", SessionState.Succeeded, 3),
                instant);
            context.InstantRecoveries.Add(new InstantRecoveryEntity
            {
                SessionId = instant.Id, HostId = "host-1", HostName = "esx1", DatastoreName = "bdfu-ir", ExportPath = "/ir/1", OverlayDirectory = "/tmp/ir",
                State = InstantRecoveryState.Running, ExportId = 4711,
                Vms = [new InstantRecoveryVmEntity { SessionId = instant.Id, RestorePointId = Guid.NewGuid(), Name = "app01", Directory = "app01" }],
            });
            await context.SaveChangesAsync(Ct);
        }

        Assert.Equal(
            "sessions: 2\ninstant-recoveries: 1\nsession: Backup \"nightly second line\" (Running)\nsession: Backup \"weekly\" (Queued)\ninstant-recovery: app01 on esx1 (Running)\n",
            await Describe());

        async Task<string> Describe()
        {
            await using var context = await db.CreateDbContextAsync(Ct);
            return await ServerBusy.DescribeAsync(context, Ct);
        }
    }

    [Fact]
    public void Release_notes_keep_web_links_and_lose_raw_html_script_links_and_pictures()
    {
        var html = ReleaseCheck.NotesHtml("""
            ## Changes

            - [Issue 12](https://github.com/o/r/issues/12), <https://example.com/x>, <mailto:dev@example.com>
            - [click](javascript:alert(1)) and <javascript:alert(2)>
            - ![chart](https://example.com/chart.png)
            <img src=x onerror=alert(3)>
            """);
        Assert.Contains("<h2", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://github.com/o/r/issues/12\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/x\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"mailto:dev@example.com\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/chart.png\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:alert(1)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"javascript", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.4.0", "0.3.0", 1)]
    [InlineData("v0.3.0", "0.3.0+abc1234", 0)]
    [InlineData("0.4.0-rc1", "0.4.0", -1)]
    [InlineData("0.4.0-rc.2", "0.4.0-rc.10", -1)]
    [InlineData("0.4.0-rc1", "0.3.9", 1)]
    [InlineData("1.0", "0.10.3", 1)]
    [InlineData("0.4.0-beta", "0.4.0-1", 1)]
    public void Versions_are_ordered_as_semantic_versioning_does(string left, string right, int expected) =>
        Assert.Equal(expected, SemVer.Compare(left, right));

    [Fact]
    public void A_release_answer_of_github_is_read_and_something_that_is_no_version_cannot_be_compared()
    {
        using var json = JsonDocument.Parse("""{"tag_name":"v0.4.0","name":"","published_at":"2026-12-20T10:00:00Z","html_url":"https://github.com/o/r/releases/tag/v0.4.0","body":"Notes"}""");
        var release = GitHubReleaseSource.Parse(json.RootElement, "https://api.github.com/repos/o/r/releases/latest");
        Assert.Equal(("0.4.0", "v0.4.0", "https://github.com/o/r/releases/tag/v0.4.0", "Notes"), (release.Version, release.Name, release.Url, release.Notes));
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero), release.PublishedUtc);
        Assert.Null(SemVer.Compare("nightly", "0.3.0"));
        Assert.Null(SemVer.Compare("0.3.0", "1.2.3.4"));
    }
}

/// <summary>Answers the update check in place of GitHub.</summary>
internal sealed class FakeReleaseSource : IReleaseSource
{
    public PublishedRelease? Next { get; set; }

    public Exception? Fails { get; set; }

    public int Calls { get; private set; }

    public string? LastRepository { get; private set; }

    public Task<PublishedRelease?> LatestAsync(string repository, CancellationToken cancellationToken)
    {
        Calls++;
        LastRepository = repository;
        return Fails is { } failure ? Task.FromException<PublishedRelease?>(failure) : Task.FromResult(Next);
    }
}
