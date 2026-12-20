using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// Backup jobs for a user with roles on object groups only: a job runs, pauses and resumes with Operator on groups that hold
/// every VM of it, never when it has VMs of other teams (the server checks the same); those are counted, not listed.
/// </summary>
public sealed class JobsPageTests : BunitContext
{
    private static readonly Guid PoolId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c1");
    private static readonly Guid OwnJob = Guid.Parse("01a1f31e-0000-7000-8000-0000000000f1");
    private static readonly Guid MixedJob = Guid.Parse("01a1f31e-0000-7000-8000-0000000000f2");
    private static readonly Guid RestoreJob = Guid.Parse("01a1f31e-0000-7000-8000-0000000000f3");
    private const string OperateText = "Needs the Operator role, or it on groups that hold every VM of the job";
    private readonly FakeApi _api = new();

    public JobsPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<LiveConnection>();
        Services.AddScoped<HelpState>();
        _api.Answers["api/jobs"] = new List<JobDto>
        {
            Job(OwnJob, "dev nightly", 0, ("vm-dev1", "dev-web01"), ("vm-dev2", "dev-db01")),
            Job(MixedJob, "shared nightly", 3, ("vm-dev1", "dev-web01")),
            Job(RestoreJob, "qa nightly", 0, ("vm-qa1", "qa-web01")),
        };
        _api.Answers["api/connections"] = new List<ConnectionDto>();
    }

    [Fact]
    public void Operator_on_groups_runs_only_jobs_whose_vms_are_all_in_them()
    {
        TestAuth.SignedIn(Services, UserRoles.None,
            new Dictionary<string, string> { ["vm-dev1"] = UserRoles.Operator, ["vm-dev2"] = UserRoles.Operator, ["vm-qa1"] = UserRoles.RestoreOperator },
            UserRoles.Operator, UserRoles.RestoreOperator);
        var cut = Render<Jobs>();
        cut.WaitForAssertion(() => Assert.Contains("qa nightly", cut.Markup, StringComparison.Ordinal));

        // Tape jobs and SQL schedules are for global roles: not asked for (they would be refused).
        Assert.DoesNotContain("GET api/tape/jobs", _api.Requests);
        Assert.DoesNotContain("GET api/copy-jobs", _api.Requests);
        Assert.DoesNotContain("GET api/sql/schedules", _api.Requests);

        Assert.Null(Gate(RunButton(cut, "dev nightly")));
        Assert.Equal(OperateText, Gate(RunButton(cut, "shared nightly")));
        Assert.Equal(OperateText, Gate(RunButton(cut, "qa nightly")));

        // The VMs of other teams are counted, not listed.
        var mixed = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("shared nightly", StringComparison.Ordinal));
        Assert.Contains("1 VM", mixed.TextContent, StringComparison.Ordinal);
        Assert.Contains("and 3 more of other teams", mixed.TextContent, StringComparison.Ordinal);

        // Every action is a button of its own: those the role does not allow are greyed out and say why, and the settings
        // can be read instead of edited. Only a narrow table (a phone) puts the rarer ones into a menu instead.
        var phoneMenus = cut.FindAll("[aria-label^='More actions for']");
        Assert.Equal(3, phoneMenus.Count);
        Assert.All(phoneMenus, menu => Assert.NotNull(menu.Closest(".n-560")));
        Assert.NotNull(Action(cut, "Run an active full of shared nightly").Closest(".c-560"));
        Assert.Equal(OperateText, Gate(Action(cut, "Run an active full of shared nightly")));
        Assert.Equal(OperateText, Gate(Action(cut, "Disable shared nightly")));
        Assert.Contains("Administrator", Gate(Action(cut, "Delete shared nightly")), StringComparison.Ordinal);
        Assert.Null(Gate(Action(cut, "Disable dev nightly")));
        Assert.Equal($"/jobs/{MixedJob}", Action(cut, "Settings of shared nightly").GetAttribute("href"));

        _api.Answers[$"api/jobs/{OwnJob}/run"] = new StartedDto(Guid.NewGuid());
        RunButton(cut, "dev nightly").Click();
        cut.WaitForAssertion(() => Assert.Contains($"POST api/jobs/{OwnJob}/run", _api.Requests));
    }

    [Fact]
    public void A_global_operator_runs_every_job_it_sees()
    {
        TestAuth.SignedIn(Services, UserRoles.Operator);
        _api.Answers["api/tape/jobs"] = new List<TapeJobDto>();
        _api.Answers["api/copy-jobs"] = new List<CopyJobDto>();
        _api.Answers["api/sql/schedules"] = new List<SqlScheduleDto>();
        var cut = Render<Jobs>();
        cut.WaitForAssertion(() => Assert.Contains("qa nightly", cut.Markup, StringComparison.Ordinal));
        Assert.All(new[] { "dev nightly", "shared nightly", "qa nightly" }, name =>Assert.False(RunButton(cut, name).HasAttribute("disabled")));
        Assert.Contains("GET api/tape/jobs", _api.Requests);
    }

    [Fact]
    public void Copy_jobs_show_what_they_copy_where_to_when_and_what_waits()
    {
        TestAuth.SignedIn(Services, UserRoles.Operator);
        _api.Answers["api/tape/jobs"] = new List<TapeJobDto>();
        _api.Answers["api/sql/schedules"] = new List<SqlScheduleDto>();
        _api.Answers["api/copy-jobs"] = new List<CopyJobDto>
        {
            new(Guid.NewGuid(), "Offsite", null, true, [Guid.NewGuid()], ["dev nightly"], Guid.NewGuid(), "Second site", "Immediate", true,
                new ScheduleDto("None", "20:00", [], "UTC"), new CopyWindowDto([DayOfWeek.Monday], "20:00", "06:00", "UTC"), 50, 14, 4, 12, 0,
                DateTimeOffset.UtcNow.AddHours(-1), "Success", null, false, 3, DateTimeOffset.UtcNow.AddHours(-30), 28),
        };
        var cut = Render<Jobs>();

        cut.WaitForAssertion(() => Assert.Contains("Offsite", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("into Second site · 28 copies", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("after each backup · 20:00–06:00 · ≤ 50 MB/s", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("3 restore point(s)", cut.Markup, StringComparison.Ordinal);
        Assert.False(RunButton(cut, "Offsite").HasAttribute("disabled"));
    }

    [Fact]
    public void A_jobs_name_opens_its_last_run_and_before_its_first_run_its_settings()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        var lastRun = Guid.NewGuid();
        var copyRun = Guid.NewGuid();
        var copyJob = Guid.NewGuid();
        _api.Answers["api/jobs"] = new List<JobDto>
        {
            Job(OwnJob, "dev nightly", 0, ("vm-dev1", "dev-web01")) with { LastSessionId = lastRun },
            Job(RestoreJob, "qa nightly", 0, ("vm-qa1", "qa-web01")),
        };
        _api.Answers["api/tape/jobs"] = new List<TapeJobDto>();
        _api.Answers["api/sql/schedules"] = new List<SqlScheduleDto>();
        _api.Answers["api/copy-jobs"] = new List<CopyJobDto>
        {
            new(copyJob, "Offsite", null, true, [OwnJob], ["dev nightly"], Guid.NewGuid(), "Second site", "Immediate", false,
                new ScheduleDto("None", "20:00", [], "UTC"), null, null, 14, 0, 0, 0, DateTimeOffset.UtcNow, "Success", null, false, 0, null, 3, copyRun),
        };
        var cut = Render<Jobs>();
        cut.WaitForAssertion(() => Assert.Contains("Offsite", cut.Markup, StringComparison.Ordinal));

        Assert.Equal($"/sessions/{lastRun}?from=jobs", NameLink(cut, "dev nightly").GetAttribute("href"));
        Assert.Equal($"/jobs/{RestoreJob}", NameLink(cut, "qa nightly").GetAttribute("href"));
        Assert.Equal($"/sessions/{copyRun}?from=jobs", NameLink(cut, "Offsite").GetAttribute("href"));

        // The settings are a button of their own next to Run, for copy jobs too.
        Assert.Equal($"/jobs/{OwnJob}", Action(cut, "Edit dev nightly").GetAttribute("href"));
        Assert.Equal($"/copy-jobs/{copyJob}", Action(cut, "Edit Offsite").GetAttribute("href"));
        Assert.Empty(cut.FindAll("[aria-label^='Actions for']"));
        Assert.Empty(cut.FindAll("[aria-label='More actions for Offsite']"));
    }

    [Fact]
    public void A_computer_job_counts_computers_with_the_computer_icon()
    {
        TestAuth.SignedIn(Services, UserRoles.Operator);
        _api.Answers["api/tape/jobs"] = new List<TapeJobDto>();
        _api.Answers["api/copy-jobs"] = new List<CopyJobDto>();
        _api.Answers["api/sql/schedules"] = new List<SqlScheduleDto>();
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(PoolId, "Computers", "Computers", string.Empty, 0, null, null, null, null, "Connected", null, null, string.Empty, false, []),
        };
        var cut = Render<Jobs>();
        cut.WaitForAssertion(() => Assert.Contains("2 computers", cut.Markup, StringComparison.Ordinal));

        var row = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("dev nightly", StringComparison.Ordinal));
        Assert.NotNull(row.QuerySelector(".kind-icon.kind-computer"));
        Assert.DoesNotContain("pool", row.TextContent, StringComparison.Ordinal);
        Assert.Contains("GET api/connections", _api.Requests);
    }

    private static JobDto Job(Guid id, string name, int hidden, params (string Id, string Name)[] vms) =>
        new(id, name, null, true, PoolId, "Lab pool", Guid.NewGuid(), "Primary", 14, new ScheduleDto("Daily", "22:00", [], "UTC"),
            [.. vms.Select(v => new JobObjectDto(v.Id, v.Name))], null, null, null, false, 4, 2, 1, "auto", 4, false, "Fail", null, HiddenObjects: hidden);

    private static IElement RunButton(IRenderedComponent<Jobs> cut, string job) => cut.Find($"button[aria-label='Run {job} now']");

    private static IElement NameLink(IRenderedComponent<Jobs> cut, string job) => cut.FindAll("tbody tr td a").First(a => a.TextContent.Trim() == job);

    private static IElement Action(IRenderedComponent<Jobs> cut, string label) => cut.Find($"[aria-label='{label}']");

    /// <summary>Why the role does not allow the action (the tooltip of its greyed-out <c>RoleGate</c>); null when it does.</summary>
    private static string? Gate(IElement action) => action.Closest(".role-gate")?.GetAttribute("title");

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
