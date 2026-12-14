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
/// The guest agents page for every role that sees it: the agent settings hold the enrollment secret and are for
/// administrators only (the server refuses them to everyone else), so the page asks for them only then and shows the VMs
/// and their agents to operators and read-only users as well.
/// </summary>
public sealed class AgentsPageTests : BunitContext
{
    private static readonly Guid PoolId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000d1");
    private readonly FakeApi _api = new();

    public AgentsPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers["api/credentials"] = new List<WindowsCredentialDto>();
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(PoolId, "XenServer", "Lab pool", "xcp1.corp.example", 443, "192.0.2.11", null, "XCP-ng", "8.3.0", "Connected", null, null, "root", false, []),
        };
        _api.Answers["api/agents"] = new List<AgentDto>
        {
            new() { Id = Guid.NewGuid(), HostName = "app01", VmNativeId = "vm-app01", Build = "net10", Version = "1.0.0", Online = true, UpToDate = true },
        };
        _api.Answers[$"api/connections/{PoolId}/inventory"] = new List<InventoryItemDto>
        {
            new("Vm", "vm-app01", "app01", null, new Dictionary<string, string> { ["powerState"] = "Running" }),
        };
    }

    [Theory]
    [InlineData(UserRoles.ReadOnly)]
    [InlineData(UserRoles.Operator)]
    public void Operators_and_readers_see_the_agents_without_the_settings(string role)
    {
        TestAuth.SignedIn(Services, role);
        Render<MudPopoverProvider>();
        var cut = Render<Agents>();

        cut.WaitForAssertion(() => Assert.Contains("app01", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("GET api/agents/settings", _api.Requests);
        Assert.DoesNotContain("Enrollment secret", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Administrators_get_the_settings_too()
    {
        TestAuth.SignedIn(Services);
        _api.Answers["api/agents/settings"] = new AgentSettingsDto { ServerUrl = "https://backup01.example.com:9555/", EnrollmentSecret = "s3cr3t", PackageDirectory = "/srv/agent" };
        Render<MudPopoverProvider>();
        var cut = Render<Agents>();

        cut.WaitForAssertion(() => Assert.Contains("app01", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("GET api/agents/settings", _api.Requests);
        Assert.Contains("ask whoever installed the server", cut.Markup, StringComparison.Ordinal);
        // Hyper-V VMs get the agent from here too (their host agents report the guests' addresses).
        Assert.Contains("?kind=XenServer,VSphere,HyperV", _api.Queries);
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            lock (Requests)
            {
                Requests.Add($"{request.Method} {path}");
                Queries.Add(request.RequestUri.Query);
            }

            return Task.FromResult(Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
