using Backdafuckup.Web.Layout;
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

    private static IRenderedComponent<MudNavGroup> Group(IRenderedComponent<NavMenu> cut, string title) =>
        cut.FindComponents<MudNavGroup>().Single(g => g.Instance.Title == title);

    /// <summary>Whether the group shows its links (its button says so to assistive technology).</summary>
    private static bool Expanded(IRenderedComponent<NavMenu> cut, string title) =>
        Group(cut, title).Find("[aria-expanded]").GetAttribute("aria-expanded") == "true";

    private static List<string> LinksOf(IRenderedComponent<NavMenu> cut, string title) =>
        [.. Group(cut, title).FindComponents<MudNavLink>().Select(l => l.Find("a").TextContent.Trim())];
}
