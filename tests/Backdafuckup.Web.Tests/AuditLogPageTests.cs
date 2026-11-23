using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The audit log page: newest first, a row opens its details, filters go to the API.</summary>
public sealed class AuditLogPageTests : BunitContext
{
    private readonly FakeApi _api = new();

    public AuditLogPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        TestAuth.SignedIn(Services);
    }

    [Fact]
    public void Events_show_who_did_what_and_a_row_opens_its_request_and_detail()
    {
        var cut = Render<AuditLog>();
        cut.WaitForAssertion(() => Assert.Contains("jobs.run", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("denied", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Read-only · console", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("1–2 of 2", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(_api.Queries, q => q.Contains("from=", StringComparison.Ordinal) && q.Contains("limit=100", StringComparison.Ordinal));

        cut.FindAll("tbody tr")[0].Click();
        cut.WaitForAssertion(() => Assert.Contains("POST /api/jobs/{id:guid}/run", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("{\"needs\":\"Operator\"}", cut.Markup, StringComparison.Ordinal);

        cut.FindAll("input").Single(i => i.GetAttribute("placeholder") == "e.g. auth, jobs.run").Change("jobs.run");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Search").Click();
        cut.WaitForAssertion(() => Assert.Contains(_api.Queries, q => q.Contains("action=jobs.run", StringComparison.Ordinal)));
        Assert.Contains("api/audit/export.csv?", cut.Markup, StringComparison.Ordinal);
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Queries)
            {
                Queries.Add(request.RequestUri!.Query);
            }

            var page = new AuditPageDto(2, 0,
            [
                new(Guid.NewGuid(), DateTimeOffset.Parse("2026-11-23T10:05:00Z"), "viewer", UserRoles.ReadOnly, "console", "jobs.run", "POST /api/jobs/{id:guid}/run", "jobs",
                    "01a2c0de-0000-7000-8000-000000000001", null, "denied", 403, "{\"needs\":\"Operator\"}", "192.0.2.10", null),
                new(Guid.NewGuid(), DateTimeOffset.Parse("2026-11-23T10:00:00Z"), "admin", UserRoles.Administrator, "console", "auth.sign-in", "POST /api/auth/login", "users",
                    null, "admin", "succeeded", null, null, "192.0.2.11", null),
            ]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(page) });
        }
    }
}
