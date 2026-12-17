using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// A run of a job, opened from the job list: it steps to the job's runs before and after it on the same page, leads to the
/// job's settings and back to the job list.
/// </summary>
public sealed class SessionDetailPageTests : BunitContext
{
    private static readonly Guid JobId = Guid.Parse("01a2a000-0000-7000-8000-0000000000f1");
    private static readonly Guid CopyJobId = Guid.Parse("01a2a000-0000-7000-8000-0000000000f2");
    private static readonly Guid Older = Guid.Parse("01a2a000-0000-7000-8000-000000000001");
    private static readonly Guid Current = Guid.Parse("01a2a000-0000-7000-8000-000000000002");
    private static readonly Guid Newer = Guid.Parse("01a2a000-0000-7000-8000-000000000003");
    private static readonly DateTimeOffset Night = new(2026, 12, 16, 4, 0, 0, TimeSpan.Zero);
    private readonly FakeApi _api = new();

    public SessionDetailPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<LiveConnection>();
        Services.AddScoped<HelpState>();
        Answer(Older, "Backup", new SessionJobRunsDto(JobId, false, 1, 3, null, null, Current, Night.AddDays(1)));
        Answer(Current, "Backup", new SessionJobRunsDto(JobId, false, 2, 3, Older, Night, Newer, Night.AddDays(2)));
        Answer(Newer, "Backup", new SessionJobRunsDto(JobId, false, 3, 3, Current, Night.AddDays(1), null, null));
    }

    [Fact]
    public void A_jobs_run_steps_to_the_runs_before_and_after_it_and_leads_to_the_job()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/sessions/{Current}?from=jobs");
        var cut = Render<SessionDetail>(p => p.Add(x => x.Id, Current));
        cut.WaitForAssertion(() => Assert.Contains("Run 2 of 3", cut.Markup, StringComparison.Ordinal));

        Assert.Equal($"/sessions/{Older}?from=jobs", cut.Find("a[aria-label='Older run']").GetAttribute("href"));
        Assert.Equal($"/sessions/{Newer}?from=jobs", cut.Find("a[aria-label='Newer run']").GetAttribute("href"));
        Assert.Equal("/jobs", cut.Find("a[aria-label='Back']").GetAttribute("href"));
        var edit = cut.FindAll("a").Single(a => a.TextContent.Trim() == "Edit job");
        Assert.Equal($"/jobs/{JobId}", edit.GetAttribute("href"));

        // The newer run loads on the same page; there is none after it.
        cut.Render(p => p.Add(x => x.Id, Newer));
        cut.WaitForAssertion(() => Assert.Contains("Run 3 of 3", cut.Markup, StringComparison.Ordinal));
        Assert.Contains($"GET api/sessions/{Newer}", _api.Requests);
        Assert.Contains($"GET api/sessions/{Newer}/log", _api.Requests);
        Assert.True(cut.Find("button[aria-label='Newer run']").HasAttribute("disabled"));
        Assert.Equal($"/sessions/{Current}?from=jobs", cut.Find("a[aria-label='Older run']").GetAttribute("href"));
    }

    [Fact]
    public void A_copy_jobs_run_shows_its_settings_to_others_and_a_session_of_no_job_has_no_runs()
    {
        TestAuth.SignedIn(Services, UserRoles.ReadOnly);
        var copy = Guid.NewGuid();
        Answer(copy, "Copy", new SessionJobRunsDto(CopyJobId, true, 1, 1, null, null, null, null));
        var cut = Render<SessionDetail>(p => p.Add(x => x.Id, copy));
        cut.WaitForAssertion(() => Assert.Contains("Run 1 of 1", cut.Markup, StringComparison.Ordinal));
        Assert.Equal($"/copy-jobs/{CopyJobId}", cut.FindAll("a").Single(a => a.TextContent.Trim() == "Job settings").GetAttribute("href"));
        Assert.Equal("/sessions", cut.Find("a[aria-label='Back']").GetAttribute("href"));

        var restore = Guid.NewGuid();
        Answer(restore, "Restore", null);
        cut.Render(p => p.Add(x => x.Id, restore));
        cut.WaitForAssertion(() => Assert.Contains($"GET api/sessions/{restore}/log", _api.Requests));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid=job-runs]")));
        Assert.DoesNotContain("Job settings", cut.Markup, StringComparison.Ordinal);
    }

    private void Answer(Guid id, string kind, SessionJobRunsDto? runs)
    {
        var session = new SessionSummaryDto(id, kind, kind == "Restore" ? "Restore web01" : "Nightly", "Succeeded", "Schedule", "Incremental",
            kind == "Backup" ? JobId : null, Night, Night, Night.AddMinutes(20), 100, 0, 0, "1 succeeded");
        _api.Answers[$"api/sessions/{id}"] = new SessionDetailDto(session, [], runs);
        _api.Answers[$"api/sessions/{id}/log"] = new List<LogEntryDto>();
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            lock (Requests)
            {
                Requests.Add($"{request.Method} {path}");
            }

            return Task.FromResult(Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
