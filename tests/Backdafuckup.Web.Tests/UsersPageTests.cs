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
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
    }

    [Fact]
    public void The_users_show_their_role_and_state_and_a_new_user_gets_the_chosen_role()
    {
        var cut = Render<Users>();
        cut.WaitForAssertion(() => Assert.Contains("vera", cut.Markup, StringComparison.Ordinal));
        var rows = cut.FindAll("tbody tr");
        Assert.Equal(3, rows.Count); // two users, one object group
        Assert.Contains("you", rows[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("local password", rows[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("locked", rows[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("never", rows[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("Vera Viewer", rows[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("SQL publisher on dev-sql", rows[1].TextContent, StringComparison.Ordinal);
        // A role from the identity provider says so and cannot be closed here.
        Assert.Contains("SQL publisher on dev-sql (identity provider)", rows[0].TextContent, StringComparison.Ordinal);
        Assert.Empty(rows[0].QuerySelectorAll(".mud-chip-close-button"));
        Assert.Single(rows[1].QuerySelectorAll(".mud-chip-close-button"));
        Assert.Contains("SQL publisher on dev-sql (Active Directory)", rows[1].TextContent, StringComparison.Ordinal);
        // The sign-in settings are on their own page now.
        Assert.DoesNotContain("Sign-in through", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("href=\"/administration/settings\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("vera: SQL publisher", rows[2].TextContent, StringComparison.Ordinal);
        Assert.Contains("1 VM or computer · 1 single instance · 1 rule", rows[2].TextContent, StringComparison.Ordinal);

        cut.FindAll("button").Single(b => b.TextContent.Contains("Add user", StringComparison.Ordinal)).Click();
        // The form's fields come first: user name, display name, password (typed as they are entered).
        cut.FindAll("input")[0].Input("otto");
        cut.FindAll("input")[2].Input("correct horse battery");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.Created));
        Assert.Equal(("otto", UserRoles.ReadOnly), (_api.Created!.RootElement.GetProperty("userName").GetString(), _api.Created.RootElement.GetProperty("role").GetString()));
    }

    [Fact]
    public void A_new_object_group_is_previewed_and_saved_with_its_members_and_rules()
    {
        var cut = Render<Users>();
        cut.WaitForAssertion(() => Assert.Contains("dev-sql", cut.Markup, StringComparison.Ordinal));
        cut.FindAll("button").Single(b => b.TextContent.Contains("New group", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.Contains("Chosen by hand", cut.Markup, StringComparison.Ordinal));
        var editor = () => cut.Find(".mud-paper-outlined");
        editor().QuerySelectorAll("input")[0].Input("qa-sql");
        cut.Find("input[placeholder='Find a VM or computer to add']").Input("sql02");
        cut.WaitForAssertion(() => Assert.Contains("qa-sql02 · Lab pool", cut.Markup, StringComparison.Ordinal));
        cut.FindAll(".mud-chip").Single(c => c.TextContent.Contains("qa-sql02", StringComparison.Ordinal)).Click();
        cut.FindAll("button").Single(b => b.TextContent.Contains("Add a rule", StringComparison.Ordinal)).Click();
        cut.Find("input[placeholder='dev-sql-*']").Change("qa-*");

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Preview").Click();
        cut.WaitForAssertion(() => Assert.Contains("The group holds 2 VMs and computers now", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("name matches qa-*", cut.Markup, StringComparison.Ordinal);

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.SavedGroup));
        var saved = _api.SavedGroup!.RootElement;
        Assert.Equal("qa-sql", saved.GetProperty("name").GetString());
        Assert.Equal("vm-2", saved.GetProperty("members")[0].GetProperty("nativeId").GetString());
        Assert.Equal(("name", "qa-*"), (saved.GetProperty("rules")[0].GetProperty("kind").GetString(), saved.GetProperty("rules")[0].GetProperty("value").GetString()));
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        private static readonly Guid Group = Guid.NewGuid();

        public JsonDocument? Created { get; private set; }

        public JsonDocument? SavedGroup { get; private set; }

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
                        new(Guid.NewGuid(), "admin", null, UserSources.Local, UserRoles.Administrator, DateTimeOffset.Parse("2026-11-23T09:00:00Z"), false, true,
                            [new ScopedRoleDto(UserRoles.SqlPublisher, Group, "dev-sql", ScopedRoleSources.Oidc)]),
                        new(Guid.NewGuid(), "vera", "Vera Viewer", UserSources.Local, UserRoles.ReadOnly, null, true, false,
                            [new ScopedRoleDto(UserRoles.SqlPublisher, Group, "dev-sql"), new ScopedRoleDto(UserRoles.SqlPublisher, Group, "dev-sql", ScopedRoleSources.Directory)]),
                    }),
                };
            }

            if (request.Method == HttpMethod.Get && path == "api/object-groups")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new List<ObjectGroupDto>
                    {
                        new(Group, "dev-sql", "Test instances", [new ObjectGroupMemberDto("vm-1", "SQLEXPRESS", "dev-sql01")], [new ObjectGroupRuleDto(ObjectGroupRuleKinds.XenTag, "dev")], 1, ["vera: SQL publisher"]),
                    }),
                };
            }

            if (request.Method == HttpMethod.Get && path == "api/object-groups/candidates")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new List<GroupObjectDto> { new("vm", "vm-1", "dev-sql01", "Lab pool", "dev"), new("vm", "vm-2", "qa-sql02", "Lab pool", string.Empty) }),
                };
            }

            if (request.Method == HttpMethod.Get && path == "api/connections")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") };
            }

            if (request.Method == HttpMethod.Post && path == "api/object-groups/preview")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ObjectGroupPreviewDto(
                        [new GroupObjectDto("vm", "vm-2", "qa-sql02", "Lab pool", "chosen by hand"), new GroupObjectDto("vm", "vm-3", "qa-web01", "Lab pool", "name matches qa-*")], [])),
                };
            }

            if (request.Method == HttpMethod.Post && path == "api/object-groups")
            {
                SavedGroup = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ObjectGroupDto(Guid.NewGuid(), "qa-sql", null, [], [], 2, [])),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
