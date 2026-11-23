using Backdafuckup.Contracts;
using Backdafuckup.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Web.Tests;

/// <summary>A signed-in user with a role for component tests (pages show or disable their actions by role).</summary>
internal static class TestAuth
{
    public static AuthState SignedIn(IServiceCollection services, string role = UserRoles.Administrator, params string[] scoped)
    {
        AuthState? auth = null;
        services.AddSingleton(sp =>
        {
            auth = new AuthState(sp.GetRequiredService<ApiClient>());
            auth.Use(new CurrentUserDto("tester", role == UserRoles.None ? [] : [role], scoped));
            return auth;
        });
        return auth!;
    }
}
