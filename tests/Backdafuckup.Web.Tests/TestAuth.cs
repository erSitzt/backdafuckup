using Backdafuckup.Contracts;
using Backdafuckup.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Web.Tests;

/// <summary>A signed-in user with a role for component tests (pages show or disable their actions by role).</summary>
internal static class TestAuth
{
    public static AuthState SignedIn(IServiceCollection services, string role = UserRoles.Administrator)
    {
        AuthState? auth = null;
        services.AddSingleton(sp =>
        {
            auth = new AuthState(sp.GetRequiredService<ApiClient>());
            auth.Use(new CurrentUserDto("tester", [role]));
            return auth;
        });
        return auth!;
    }
}
