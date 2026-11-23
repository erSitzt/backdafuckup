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
    public void The_role_comes_from_the_signed_in_users_roles_the_highest_one()
    {
        var auth = new AuthState(new ApiClient(new HttpClient { BaseAddress = new Uri("https://backup.test/") }));
        auth.Use(new CurrentUserDto("someone", [UserRoles.ReadOnly, UserRoles.Operator, "Unrelated"]));
        Assert.Equal((UserRoles.Operator, true, false), (auth.Role, auth.Can(UserRoles.RestoreOperator), auth.Can(UserRoles.Administrator)));
        auth.Use(null);
        Assert.False(auth.Can(UserRoles.ReadOnly));
    }
}
