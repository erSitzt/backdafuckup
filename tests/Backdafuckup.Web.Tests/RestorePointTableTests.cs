using AngleSharp.Dom;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// The restore points of a VM for a user with roles on object groups: the restores of a VM or computer of its groups are
/// offered, of any other greyed out with the role they need; a computer as a VM needs the global role, verify Operator.
/// </summary>
public sealed class RestorePointTableTests : BunitContext
{
    private const string RestoreOn = "Needs the Restore operator role (or it on a group that holds this)";
    private const string OperateOn = "Needs the Operator role (or it on a group that holds this)";

    public RestorePointTableTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        TestAuth.SignedIn(Services, UserRoles.None,
            new Dictionary<string, string> { ["vm-dev1"] = UserRoles.RestoreOperator, ["pc-dev1"] = UserRoles.RestoreOperator },
            UserRoles.RestoreOperator);
    }

    [Fact]
    public void A_vm_of_the_groups_is_restored_another_is_greyed_out()
    {
        var menus = Render<MudPopoverProvider>();
        var cut = Render<RestorePointTable>(p => p.Add(t => t.Points, [Point("vm-dev1", "dev-web01", sql: true), Point("vm-other", "hr-db01")]));

        var rows = cut.FindAll("tbody tr");
        Assert.Null(Gate(RestoreButton(rows[0])));
        Assert.Equal(RestoreOn, Gate(RestoreButton(rows[1])));

        RestoreButton(cut.FindAll("tbody tr")[0]).Click();
        menus.WaitForAssertion(() => Assert.Contains("Entire VM", menus.Markup, StringComparison.Ordinal));
        Assert.False(Disabled(MenuItem(menus, "Entire VM")));
        Assert.False(Disabled(MenuItem(menus, "Files and folders")));
        Assert.False(Disabled(MenuItem(menus, "SQL Server databases")));
        Assert.Null(MenuItem(menus, "Entire VM").GetAttribute("title"));

        // Verify needs Operator, delete an administrator.
        cut.FindAll("button[aria-label='Verify or delete']")[0].Click();
        menus.WaitForAssertion(() => Assert.Contains("Verify all data", menus.Markup, StringComparison.Ordinal));
        Assert.True(Disabled(MenuItem(menus, "Verify all data")));
        Assert.Equal(OperateOn, MenuItem(menus, "Verify all data").GetAttribute("title"));
        Assert.True(Disabled(MenuItem(menus, "Delete restore point")));
    }

    [Fact]
    public void A_computer_of_the_groups_gives_its_files_back_but_becomes_a_vm_with_the_global_role_only()
    {
        var menus = Render<MudPopoverProvider>();
        var cut = Render<RestorePointTable>(p => p.Add(t => t.Points, [Point("pc-dev1", "DEV-PC01", kind: RestorePointObjectKinds.Computer)]));

        RestoreButton(cut.Find("tbody tr")).Click();
        menus.WaitForAssertion(() => Assert.Contains("As a VM", menus.Markup, StringComparison.Ordinal));
        Assert.True(Disabled(MenuItem(menus, "As a VM (XCP-ng, vSphere or Hyper-V)")));
        Assert.Equal(RoleNeeds.ComputerAsVmText, MenuItem(menus, "As a VM (XCP-ng, vSphere or Hyper-V)").GetAttribute("title"));
        Assert.True(Disabled(MenuItem(menus, "Instant recovery as a VM (vSphere, XCP-ng or Hyper-V)")));
        Assert.False(Disabled(MenuItem(menus, "Files and folders")));
    }

    [Fact]
    public void An_immutable_restore_point_says_until_when_and_cannot_be_deleted_before_even_by_an_administrator()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        var until = DateTimeOffset.UtcNow.AddDays(20);
        var menus = Render<MudPopoverProvider>();
        var cut = Render<RestorePointTable>(p => p.Add(t => t.Points,
            [Point("vm-dev1", "dev-web01") with { ImmutableUntilUtc = until }, Point("vm-dev1", "dev-web01") with { ImmutableUntilUtc = DateTimeOffset.UtcNow.AddMinutes(-1) }]));

        var rows = cut.FindAll("tbody tr");
        Assert.StartsWith("immutable until", rows[0].QuerySelector("[data-testid=restore-point-immutable]")!.TextContent.Trim(), StringComparison.Ordinal);
        Assert.Null(rows[1].QuerySelector("[data-testid=restore-point-immutable]"));

        cut.FindAll("button[aria-label='Verify or delete']")[0].Click();
        menus.WaitForAssertion(() => Assert.Contains("Delete restore point (immutable)", menus.Markup, StringComparison.Ordinal));
        var locked = MenuItem(menus, "Delete restore point (immutable)");
        Assert.True(Disabled(locked));
        Assert.StartsWith("Immutable until", locked.GetAttribute("title"), StringComparison.Ordinal);

        cut.FindAll("button[aria-label='Verify or delete']")[1].Click();
        menus.WaitForAssertion(() => Assert.False(Disabled(MenuItem(menus, "Delete restore point"))));
    }

    private static RestorePointDto Point(string vm, string name, bool sql = false, string kind = RestorePointObjectKinds.Vm) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dev nightly", Guid.NewGuid(), vm, name, DateTimeOffset.UtcNow.AddHours(-3), "Incremental", "Available",
            40L << 30, 2L << 30, [new RestorePointDiskDto("0", "disk0", 40L << 30, "sr-1", "SR 1", "Incremental", null, 0, 0)], [], 2, 4L << 30, "uefi",
            SqlDatabaseCount: sql ? 3 : null, ObjectKind: kind);

    private static IElement RestoreButton(IElement row) => row.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Restore");

    /// <summary>The tooltip of the greyed-out gate around the button, or null when the button is offered as it is.</summary>
    private static string? Gate(IElement button) => button.Closest("span.role-gate")?.GetAttribute("title");

    private static IElement MenuItem(IRenderedComponent<MudPopoverProvider> menus, string text) =>
        menus.FindAll(".mud-menu-item").Single(i => i.TextContent.Trim() == text);

    private static bool Disabled(IElement item) =>
        item.ClassList.Contains("mud-menu-item-disabled") || item.HasAttribute("disabled") || item.GetAttribute("aria-disabled") == "true";
}
