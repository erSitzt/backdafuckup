using Backdafuckup.Contracts;
using Backdafuckup.Web.Layout;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The navigation grouped by task; Administration folded away unless one of its pages is open.</summary>
public sealed class NavMenuTests : BunitContext
{
    public NavMenuTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    [Fact]
    public void The_groups_follow_the_tasks_and_administration_opens_only_on_its_pages()
    {
        SignIn(UserRoles.Administrator);
        var cut = Render<NavMenu>();
        Assert.Equal(["Restore", "Sources", "Backup Infrastructure", "Storage Hardware", "Administration"],
            cut.FindComponents<MudNavGroup>().Select(g => g.Instance.Title));
        Assert.Equal(["Repositories", "Backup Proxies", "Guest Agents"], LinksOf(cut, "Backup Infrastructure"));
        Assert.Equal(["Storage Systems", "Tape"], LinksOf(cut, "Storage Hardware"));
        Assert.False(Expanded(cut, "Administration"));
        Assert.True(Expanded(cut, "Sources"));

        Services.GetRequiredService<NavigationManager>().NavigateTo("/api-tokens");
        cut.WaitForAssertion(() => Assert.True(Expanded(cut, "Administration")));
    }

    [Theory]
    [InlineData(UserRoles.Administrator, true)]
    [InlineData(UserRoles.Operator, false)]
    [InlineData(UserRoles.ReadOnly, false)]
    public void Users_audit_and_settings_are_in_the_menu_for_administrators_only(string role, bool shown)
    {
        SignIn(role);
        var cut = Render<NavMenu>();
        Assert.Equal(shown, LinksOf(cut, "Administration").Contains("Users & Roles"));
        Assert.Equal(shown, LinksOf(cut, "Administration").Contains("Audit Log"));
        Assert.Equal(shown, LinksOf(cut, "Administration").Contains("Settings"));
    }

    [Fact]
    public void A_sql_publisher_without_a_global_role_gets_the_sql_area_only()
    {
        SignIn(UserRoles.None, UserRoles.SqlPublisher);
        var cut = Render<NavMenu>();
        Assert.Empty(cut.FindComponents<MudNavGroup>());
        Assert.Equal(["SQL Server", "API Tokens", "Help", "About"], cut.FindComponents<MudNavLink>().Select(l => l.Find("a").TextContent.Trim()));
    }

    [Fact]
    public void A_restore_operator_on_a_group_without_a_global_role_gets_the_pages_of_its_objects()
    {
        SignIn(UserRoles.None, UserRoles.RestoreOperator);
        var cut = Render<NavMenu>();
        Assert.Empty(cut.FindComponents<MudNavGroup>());
        Assert.Equal(["Backup Jobs", "History", "Backups & Restore", "Instant Recovery", "SQL Server", "API Tokens", "Help", "About"],
            cut.FindComponents<MudNavLink>().Select(l => l.Find("a").TextContent.Trim()));
    }

    [Fact]
    public void Read_only_on_a_group_has_no_instant_recovery_and_a_sql_publisher_besides_it_no_sql_only_menu()
    {
        SignIn(UserRoles.None, UserRoles.ReadOnly, UserRoles.SqlPublisher);
        var cut = Render<NavMenu>();
        Assert.Empty(cut.FindComponents<MudNavGroup>());
        Assert.Equal(["Backup Jobs", "History", "Backups & Restore", "SQL Server", "API Tokens", "Help", "About"],
            cut.FindComponents<MudNavLink>().Select(l => l.Find("a").TextContent.Trim()));
    }

    [Fact]
    public void A_global_role_keeps_the_full_menu_next_to_roles_on_groups()
    {
        SignIn(UserRoles.ReadOnly, UserRoles.Operator);
        var cut = Render<NavMenu>();
        Assert.Contains("Sources", cut.FindComponents<MudNavGroup>().Select(g => g.Instance.Title));
        Assert.Contains("Home", cut.FindComponents<MudNavLink>().Select(l => l.Find("a").TextContent.Trim()));
    }

    private void SignIn(string role, params string[] scoped)
    {
        Services.AddSingleton(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        TestAuth.SignedIn(Services, role, scoped);
    }

    private static IRenderedComponent<MudNavGroup> Group(IRenderedComponent<NavMenu> cut, string title) =>
        cut.FindComponents<MudNavGroup>().Single(g => g.Instance.Title == title);

    /// <summary>Whether the group shows its links (its button says so to assistive technology).</summary>
    private static bool Expanded(IRenderedComponent<NavMenu> cut, string title) =>
        Group(cut, title).Find("[aria-expanded]").GetAttribute("aria-expanded") == "true";

    private static List<string> LinksOf(IRenderedComponent<NavMenu> cut, string title) =>
        [.. Group(cut, title).FindComponents<MudNavLink>().Select(l => l.Find("a").TextContent.Trim())];
}
