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
/// The virtualization page offers only what the user's role allows: adding and removing a pool or vCenter needs an
/// administrator, a rescan an operator (as the server's endpoints do). Anything else is greyed out with the role it needs.
/// </summary>
public sealed class PoolsPageTests : BunitContext
{
    private static readonly Guid PoolId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c1");
    private readonly FakeApi _api = new();

    public PoolsPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(PoolId, "XenServer", "Lab pool", "xcp1.corp.example", 443, "192.0.2.11", null, "XCP-ng", "8.3.0", "Connected", null, null, "root", false, []),
        };
    }

    [Theory]
    [InlineData(UserRoles.ReadOnly, false, false)]
    [InlineData(UserRoles.RestoreOperator, false, false)]
    [InlineData(UserRoles.Operator, true, false)]
    [InlineData(UserRoles.Administrator, true, true)]
    public void Rescan_and_remove_are_greyed_out_with_the_role_they_need(string role, bool canRescan, bool canRemove)
    {
        TestAuth.SignedIn(Services, role);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();
        cut.WaitForAssertion(() => Assert.Contains("Lab pool", cut.Markup, StringComparison.Ordinal));

        Assert.Equal(canRescan ? null : "Needs the Operator role", NeedsRole(Button(cut, "Rescan")));
        Assert.Equal(canRemove ? null : "Needs the Administrator role", NeedsRole(Button(cut, "Remove")));
        Assert.Equal(canRemove ? null : "Needs the Administrator role", NeedsRole(Button(cut, "Add pool or vCenter")));

        if (canRescan)
        {
            _api.Answers[$"api/connections/{PoolId}/rescan"] = new { };
            Button(cut, "Rescan").Click();
            cut.WaitForAssertion(() => Assert.Contains($"POST api/connections/{PoolId}/rescan", _api.Requests));
        }
    }

    [Fact]
    public void An_administrator_changes_the_account_which_the_server_signs_in_with_first()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();
        cut.WaitForAssertion(() => Assert.Contains("Lab pool", cut.Markup, StringComparison.Ordinal));
        Button(cut, "Change account").Click();

        // The stored user is filled in; the password is asked for.
        cut.WaitForAssertion(() => Assert.Contains("keeps it only when it reaches this pool", cut.Markup, StringComparison.Ordinal));
        Assert.Contains(cut.FindAll("input"), i => i.GetAttribute("value") == "root");
        Assert.True(Button(cut, "Sign in and save").HasAttribute("disabled"));
        var password = cut.FindAll("label").Single(l => l.TextContent.Trim() == "Password").GetAttribute("for");
        cut.Find($"input[id='{password}']").Input("new-secret");
        _api.Answers[$"api/connections/{PoolId}/account"] = new ConnectionDto(PoolId, "XenServer", "Lab pool", "xcp1.corp.example", 443, "192.0.2.11", null, "XCP-ng", "8.3.0", "Connected", null, null, "root", false, []);
        Button(cut, "Sign in and save").Click();
        cut.WaitForAssertion(() => Assert.Contains($"PUT api/connections/{PoolId}/account", _api.Requests));
    }

    private static IElement Button(IRenderedComponent<Pools> cut, string label) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == label);

    /// <summary>The tooltip of the greyed-out gate around the button, or null when the button is offered as it is.</summary>
    private static string? NeedsRole(IElement button)
    {
        var gate = button.Closest("span.role-gate");
        if (gate is not null)
        {
            Assert.Equal("true", gate.GetAttribute("aria-disabled"));
        }

        return gate?.GetAttribute("title");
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
