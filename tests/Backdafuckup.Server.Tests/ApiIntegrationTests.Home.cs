using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Arrays;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>The home screen: its data per card, each user's layout and the default for everyone, and the retry of failed VMs.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Home_layouts_are_per_user_with_a_default_for_everyone_that_only_administrators_save()
    {
        var admin = await SignedInClientAsync();
        var builtIn = await Read<HomeLayoutStateDto>(admin.GetAsync("/api/home/layout", Ct));
        Assert.False(builtIn.IsCustom);
        Assert.True(builtIn.CanSaveDefault);
        Assert.Equal(HomeStyles.Overview, builtIn.Layout.Style);
        Assert.Equal(HomeCards.All, builtIn.Layout.Cards.Select(c => c.Id));
        Assert.Equal(HomeCards.DefaultVisible, builtIn.Layout.Cards.Where(c => c.Visible).Select(c => c.Id));

        // Mine: unknown cards dropped, the ones not named appended hidden.
        var mine = await Read<HomeLayoutStateDto>(admin.PutAsJsonAsync("/api/home/layout",
            new HomeLayoutDto(HomeStyles.Timeline, HomeDensities.Compact, [new(HomeCards.Sql, true), new("no-such-card", true), new(HomeCards.Kpis, false)]), Ct));
        Assert.True(mine.IsCustom);
        Assert.Equal(HomeStyles.Timeline, mine.Layout.Style);
        Assert.Equal([HomeCards.Sql, HomeCards.Kpis], mine.Layout.Cards.Take(2).Select(c => c.Id));
        Assert.Equal(HomeCards.All.Count, mine.Layout.Cards.Count);
        Assert.Equal([HomeCards.Sql], mine.Layout.Cards.Where(c => c.Visible).Select(c => c.Id));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/home/layout", new HomeLayoutDto("tiles", HomeDensities.Compact, []), Ct)).StatusCode);

        // A second user, no administrator: the built-in layout, and no default for everyone.
        var users = _factory!.Services.CreateScope().ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        Assert.True((await users.CreateAsync(new AppUser { UserName = "operator" }, "another horse battery")).Succeeded);
        var operatorClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, BaseAddress = new Uri("https://localhost") });
        operatorClient.DefaultRequestHeaders.Add(ApiHeaders.Csrf, "1");
        await Ok(operatorClient.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("operator", "another horse battery"), Ct));
        var theirs = await Read<HomeLayoutStateDto>(operatorClient.GetAsync("/api/home/layout", Ct));
        Assert.False(theirs.CanSaveDefault);
        Assert.Equal(HomeStyles.Overview, theirs.Layout.Style);
        var wall = new HomeLayoutDto(HomeStyles.Wall, HomeDensities.Comfortable, [new(HomeCards.Running, true), new(HomeCards.Upcoming, true)]);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PutAsJsonAsync("/api/home/layout/default", wall, Ct)).StatusCode);

        // The administrator's default applies to everyone without a layout of their own, until they save one, and again after a reset.
        await Ok(admin.PutAsJsonAsync("/api/home/layout/default", wall, Ct));
        Assert.Equal(HomeStyles.Wall, (await Read<HomeLayoutStateDto>(operatorClient.GetAsync("/api/home/layout", Ct))).Layout.Style);
        Assert.Equal(HomeStyles.Timeline, (await Read<HomeLayoutStateDto>(admin.GetAsync("/api/home/layout", Ct))).Layout.Style);
        await Ok(operatorClient.PutAsJsonAsync("/api/home/layout", new HomeLayoutDto(HomeStyles.Compact, HomeDensities.Compact, []), Ct));
        Assert.Equal(HomeStyles.Compact, (await Read<HomeLayoutStateDto>(operatorClient.GetAsync("/api/home/layout", Ct))).Layout.Style);
        var reset = await Read<HomeLayoutStateDto>(operatorClient.DeleteAsync("/api/home/layout", Ct));
        Assert.False(reset.IsCustom);
        Assert.Equal(HomeStyles.Wall, reset.Layout.Style);
        Assert.Equal([HomeCards.Running, HomeCards.Upcoming], reset.Layout.Cards.Where(c => c.Visible).Select(c => c.Id));
    }

    [Fact]
    public async Task Home_data_fills_only_the_cards_asked_for_and_says_what_needs_attention_and_what_runs_next()
    {
        var client = await SignedInClientAsync();
        var (app07, _) = _pool.AddVm("app07", 8L << 20);
        var (app08, _) = _pool.AddVm("app08", 8L << 20);
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        var created = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Nightly",
            ConnectionId = connection.Id,
            RepositoryId = repository.Id,
            RetentionPoints = 7,
            Schedule = new ScheduleDto("Daily", "23:30", [], "UTC"),
            Objects = [new JobObjectDto(app07, "app07"), new JobObjectDto(app08, "app08")],
        }, Ct));

        // Three earlier runs of 10, 20 and 30 minutes, then tonight: app07 failed, app08 failed first and then succeeded.
        var now = DateTimeOffset.UtcNow;
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            foreach (var (daysAgo, minutes) in new[] { (4, 10), (3, 20), (2, 30) })
            {
                var start = now.AddDays(-daysAgo);
                db.Sessions.Add(new SessionEntity
                {
                    Kind = SessionKind.Backup, JobId = created.Id, Name = "Nightly", TriggeredBy = "schedule", State = SessionState.Succeeded,
                    CreatedUtc = start, StartedUtc = start, EndedUtc = start.AddMinutes(minutes),
                });
            }

            var failed = new SessionEntity
            {
                Kind = SessionKind.Backup, JobId = created.Id, Name = "Nightly", TriggeredBy = "schedule", State = SessionState.Failed,
                CreatedUtc = now.AddHours(-5), StartedUtc = now.AddHours(-5), EndedUtc = now.AddHours(-4),
            };
            failed.Tasks.Add(new SessionTaskEntity { ObjectNativeId = app07, ObjectName = "app07", State = SessionState.Failed, StartedUtc = now.AddHours(-5), EndedUtc = now.AddHours(-4), Error = "the proxy's iSCSI login was refused\nmore" });
            failed.Tasks.Add(new SessionTaskEntity { ObjectNativeId = app08, ObjectName = "app08", State = SessionState.Failed, StartedUtc = now.AddHours(-5), EndedUtc = now.AddHours(-4) });
            db.Sessions.Add(failed);
            var later = new SessionEntity
            {
                Kind = SessionKind.Backup, JobId = created.Id, Name = "Nightly (retry of 1 VM)", TriggeredBy = "admin", State = SessionState.Succeeded,
                CreatedUtc = now.AddHours(-3), StartedUtc = now.AddHours(-3), EndedUtc = now.AddHours(-2), Parameters = $"{{\"Objects\":[\"{app08}\"]}}",
            };
            later.Tasks.Add(new SessionTaskEntity { ObjectNativeId = app08, ObjectName = "app08", State = SessionState.Succeeded, StartedUtc = now.AddHours(-3), EndedUtc = now.AddHours(-2) });
            db.Sessions.Add(later);

            // A proxy away for an hour; SQL log backups of a job three hours late.
            db.Proxies.Add(new ProxyEntity { Name = "win-proxy-1", CreatedUtc = now.AddDays(-1), EnrolledUtc = now.AddDays(-1), KeyHash = new byte[32], LastSeenUtc = now.AddHours(-1) });
            var job = await db.Jobs.SingleAsync(j => j.Id == created.Id, Ct);
            job.SqlBackup.Enabled = true;
            job.SqlBackup.LogIntervalMinutes = 60;
            db.SqlBackupSchedules.Add(new SqlBackupScheduleEntity { JobId = created.Id, VmNativeId = app07, NextLogUtc = now.AddHours(-3), NextFullUtc = now.AddHours(10) });
            await db.SaveChangesAsync(Ct);
        }

        // Only the cards asked for.
        var kpisOnly = await Read<HomeDto>(client.GetAsync("/api/home?cards=kpis", Ct));
        Assert.NotNull(kpisOnly.Kpis);
        Assert.Null(kpisOnly.Attention);
        Assert.Null(kpisOnly.Timeline);
        Assert.Equal(1, kpisOnly.Kpis.VmsFailed);
        Assert.Equal(1, kpisOnly.Kpis.VmsOk);

        var home = await Read<HomeDto>(client.GetAsync("/api/home?cards=attention,upcoming,timeline,repos,infra,sql", Ct));

        // Needs attention: app07 failed, with a retry of just it; app08 succeeded later and is not named; the proxy; the late logs.
        var vm = Assert.Single(home.Attention!, a => a.Kind == "vm-failed");
        Assert.Equal("app07 failed", vm.Title);
        Assert.Contains("the proxy's iSCSI login was refused", vm.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("more", vm.Detail, StringComparison.Ordinal);
        Assert.Equal(HomeSeverities.Error, vm.Severity);
        Assert.Equal($"api/jobs/{created.Id}/run", vm.Action!.Path);
        Assert.Contains(app07, vm.Action.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(home.Attention!, a => a.Title.Contains("app08", StringComparison.Ordinal));
        var attention = string.Join("; ", home.Attention!.Select(a => $"{a.Kind}: {a.Title}"));
        Assert.True(home.Attention!.Any(a => a.Kind == "proxy-offline" && a.Title == "Proxy win-proxy-1 is offline"), attention);
        Assert.True(home.Attention!.Any(a => a.Kind == "sql-log-late" && a.Title == "SQL log backups of app07 are late"), attention);
        Assert.Equal(HomeSeverities.Error, home.Attention![0].Severity);

        // Next 24 hours: tonight's run with the median of the earlier ones, the SQL logs as one line and the full backup.
        var run = Assert.Single(home.Upcoming!, p => p.Kind == "backup");
        Assert.Equal("Nightly", run.Name);
        Assert.Equal(TimeSpan.FromMinutes(20), run.EstimatedDuration);
        Assert.Equal("2 VM(s) · Local", run.Detail);
        Assert.Equal(23, run.StartUtc!.Value.Hour);
        Assert.Equal(60, Assert.Single(home.Upcoming!, p => p.Kind == "sql-log").RepeatMinutes);
        Assert.Single(home.Upcoming!, p => p.Kind == "sql-full");

        // Time line: the job's lane with its runs of the last day, tonight's plan, and the run before as its shadow.
        var lane = Assert.Single(home.Timeline!.Lanes, l => l.Key == $"backup:{created.Id}");
        Assert.Equal([HomeSpanStates.Failed, HomeSpanStates.Succeeded, HomeSpanStates.Planned], lane.Spans.Select(s => s.State));
        Assert.Equal(TimeSpan.FromMinutes(20), lane.Spans[2].EndUtc - lane.Spans[2].StartUtc);
        Assert.Equal(TimeSpan.FromMinutes(30), lane.PreviousRun!.EndUtc - lane.PreviousRun.StartUtc);

        Assert.Contains(home.Repositories!, r => r.Id == repository.Id && r.TotalBytes > 0);
        Assert.Contains(home.Infrastructure!, r => r.Kind == "proxies" && r.Ok == 0 && r.Total == 1 && r.State == "warning");
        Assert.True(Assert.Single(home.Sql!).LogLate);
    }

    [Fact]
    public async Task A_repository_growing_fast_is_named_with_its_days_left()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        var before = Assert.Single((await Read<HomeDto>(client.GetAsync("/api/home?cards=repos", Ct))).Repositories!, r => r.Id == repository.Id);
        Assert.Null(before.GrowthPerWeekBytes);

        // A week ago it held a fifth of today's free space per day less: about five days left.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            var perDay = before.FreeBytes / 5;
            db.RepositorySpaceSamples.Add(new RepositorySpaceSampleEntity
            {
                RepositoryId = repository.Id, Day = today.AddDays(-7), TotalBytes = before.TotalBytes, FreeBytes = before.FreeBytes + (7 * perDay), SampledUtc = DateTimeOffset.UtcNow.AddDays(-7),
            });
            await db.SaveChangesAsync(Ct);
        }

        var home = await Read<HomeDto>(client.GetAsync("/api/home?cards=repos,attention,kpis", Ct));
        var after = Assert.Single(home.Repositories!, r => r.Id == repository.Id);
        Assert.Equal(7, after.HistoryDays);
        Assert.InRange(after.DaysLeft!.Value, 4.5, 5.5);
        Assert.Contains(home.Attention!, a => a.Kind == "repository-space" && a.Title.StartsWith("Local is ", StringComparison.Ordinal) && a.Detail!.StartsWith("about ", StringComparison.Ordinal));
        Assert.Equal("Local", home.Kpis!.FullestRepository);
    }

    [Fact]
    public async Task A_retry_backs_up_only_the_vms_it_names()
    {
        var client = await SignedInClientAsync();
        var (app01, _) = _pool.AddVm("app01", 8L << 20);
        var (app02, _) = _pool.AddVm("app02", 8L << 20);
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Two VMs", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7,
            Schedule = new ScheduleDto("None", "22:00", [], "UTC"), Objects = [new JobObjectDto(app01, "app01"), new JobObjectDto(app02, "app02")],
        }, Ct));

        var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(Objects: [app02]), Ct));
        var session = await WaitForSessionAsync(client, started.SessionId);
        Assert.Equal("Succeeded", session.Session.State);
        Assert.Equal("Two VMs (retry of 1 VM)", session.Session.Name);
        Assert.Equal("app02", Assert.Single(session.Tasks).ObjectName);
    }
}
