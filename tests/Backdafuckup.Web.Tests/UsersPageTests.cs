using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>Users &amp; Roles: the users with source, role, last sign-in and lock state; a new local user with a role.</summary>
public sealed class UsersPageTests : BunitContext
{
    private readonly FakeApi _api = new();

    public UsersPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        TestAuth.SignedIn(Services);
    }

    [Fact]
    public void The_users_show_their_role_and_state_and_a_new_user_gets_the_chosen_role()
    {
        var cut = Render<Users>();
        cut.WaitForAssertion(() => Assert.Contains("vera", cut.Markup, StringComparison.Ordinal));
        var rows = cut.FindAll("tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Contains("you", rows[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("local password", rows[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("locked", rows[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("never", rows[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("Vera Viewer", rows[1].TextContent, StringComparison.Ordinal);

        cut.FindAll("button").Single(b => b.TextContent.Contains("Add user", StringComparison.Ordinal)).Click();
        // The form's fields come first: user name, display name, password (typed as they are entered).
        cut.FindAll("input")[0].Input("otto");
        cut.FindAll("input")[2].Input("correct horse battery");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.Created));
        Assert.Equal(("otto", UserRoles.ReadOnly), (_api.Created!.RootElement.GetProperty("userName").GetString(), _api.Created.RootElement.GetProperty("role").GetString()));
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public JsonDocument? Created { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (request.Method == HttpMethod.Post && path == "api/users")
            {
                Created = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new UserDto(Guid.NewGuid(), "otto", null, UserSources.Local, UserRoles.ReadOnly, null, false, false)),
                };
            }

            if (request.Method == HttpMethod.Get && path == "api/users")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new List<UserDto>
                    {
                        new(Guid.NewGuid(), "admin", null, UserSources.Local, UserRoles.Administrator, DateTimeOffset.Parse("2026-11-23T09:00:00Z"), false, true),
                        new(Guid.NewGuid(), "vera", "Vera Viewer", UserSources.Local, UserRoles.ReadOnly, null, true, false),
                    }),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
