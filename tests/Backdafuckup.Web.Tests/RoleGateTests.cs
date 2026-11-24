using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Web.Tests;

/// <summary>An action that needs a role: as it is with the role, disabled and explained without it, or left out.</summary>
public sealed class RoleGateTests : BunitContext
{
    [Theory]
    [InlineData(UserRoles.ReadOnly, false)]
    [InlineData(UserRoles.RestoreOperator, false)]
    [InlineData(UserRoles.Operator, true)]
    [InlineData(UserRoles.Administrator, true)]
    public void An_action_for_operators_is_disabled_and_explained_below_that_role(string role, bool allowed)
    {
        Services.AddSingleton(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        TestAuth.SignedIn(Services, role);
        var cut = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.Operator).AddChildContent("<button id=\"run\">Run</button>"));
        Assert.NotNull(cut.Find("#run"));
        Assert.Equal(!allowed, cut.FindAll("span.role-gate").Count == 1);
        if (!allowed)
        {
            Assert.Equal("Needs the Operator role", cut.Find("span.role-gate").GetAttribute("title"));
        }

        var hidden = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.Operator).Add(g => g.Hide, true).AddChildContent("<button id=\"hide\">Run</button>"));
        Assert.Equal(allowed, hidden.FindAll("#hide").Count == 1);
    }

    [Fact]
    public void A_scoped_role_opens_an_action_that_allows_it_and_no_other()
    {
        Services.AddSingleton(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        TestAuth.SignedIn(Services, UserRoles.ReadOnly, UserRoles.SqlPublisher);
        var publish = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.RestoreOperator).Add(g => g.OrScoped, UserRoles.SqlPublisher).AddChildContent("<button id=\"publish\">Publish</button>"));
        Assert.Empty(publish.FindAll("span.role-gate"));
        var restore = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.RestoreOperator).AddChildContent("<button id=\"restore\">Restore</button>"));
        Assert.Equal("Needs the Restore operator role", restore.Find("span.role-gate").GetAttribute("title"));

        var viewer = new AuthState(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        viewer.Use(new CurrentUserDto("viewer", [UserRoles.ReadOnly]));
        Assert.False(viewer.Can(UserRoles.RestoreOperator, UserRoles.SqlPublisher));
        var dev = new AuthState(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        dev.Use(new CurrentUserDto("dev", [UserRoles.ReadOnly], [UserRoles.SqlPublisher]));
        Assert.Equal((UserRoles.ReadOnly, true, false), (dev.Role, dev.Can(UserRoles.RestoreOperator, UserRoles.SqlPublisher), dev.Can(UserRoles.RestoreOperator)));
    }

    [Fact]
    public void A_role_on_a_group_opens_an_action_on_its_objects_and_the_page_may_decide_with_its_own_words()
    {
        Services.AddSingleton(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        TestAuth.SignedIn(Services, UserRoles.None, new Dictionary<string, string> { ["vm-1"] = UserRoles.RestoreOperator }, UserRoles.RestoreOperator);
        var own = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.RestoreOperator).Add(g => g.On, "vm-1").AddChildContent("<button>Restore</button>"));
        Assert.Empty(own.FindAll("span.role-gate"));
        var other = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.RestoreOperator).Add(g => g.On, "vm-2").AddChildContent("<button>Restore</button>"));
        Assert.Equal("Needs the Restore operator role (or it on a group that holds this)", other.Find("span.role-gate").GetAttribute("title"));
        var both = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.RestoreOperator).Add(g => g.OnAll, ["vm-1", "vm-2"]).AddChildContent("<button>Restore</button>"));
        Assert.Single(both.FindAll("span.role-gate"));

        // Allow decides over the role (the server checks the objects), Title says why not.
        var allowed = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.Operator).Add(g => g.Allow, true).AddChildContent("<button>Stop</button>"));
        Assert.Empty(allowed.FindAll("span.role-gate"));
        var refused = Render<RoleGate>(p => p.Add(g => g.Min, UserRoles.RestoreOperator).Add(g => g.On, "vm-1").Add(g => g.Allow, false).Add(g => g.Title, "Not as a VM")
            .AddChildContent("<button>As a VM</button>"));
        Assert.Equal("Not as a VM", refused.Find("span.role-gate").GetAttribute("title"));
    }

    [Fact]
    public void A_control_a_gate_cannot_wrap_gets_the_gates_words_as_its_title_and_none_when_allowed()
    {
        var dev = new AuthState(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        dev.Use(new CurrentUserDto("dev", [UserRoles.ReadOnly], [UserRoles.SqlPublisher]));
        Assert.Equal("Needs the Operator role", dev.Needs(UserRoles.Operator));
        Assert.Equal("Needs the Restore operator role", dev.Needs(UserRoles.RestoreOperator));
        Assert.Null(dev.Needs(UserRoles.RestoreOperator, UserRoles.SqlPublisher));
        Assert.Null(dev.Needs(UserRoles.ReadOnly));
        Assert.Equal("Needs the Restore operator role or SQL publisher on an object group", RoleNeeds.Text(UserRoles.RestoreOperator, UserRoles.SqlPublisher));
    }

    [Fact]
    public void The_role_comes_from_the_signed_in_users_roles_the_highest_one()
    {
        var auth = new AuthState(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        auth.Use(new CurrentUserDto("someone", [UserRoles.ReadOnly, UserRoles.Operator, "Unrelated"]));
        Assert.Equal((UserRoles.Operator, true, false), (auth.Role, auth.Can(UserRoles.RestoreOperator), auth.Can(UserRoles.Administrator)));
        auth.Use(null);
        Assert.False(auth.Can(UserRoles.ReadOnly));
    }
}
