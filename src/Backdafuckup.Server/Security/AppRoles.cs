using System.Security.Claims;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Api;
using Microsoft.AspNetCore.Authorization;

namespace Backdafuckup.Server.Security;

/// <summary>
/// The four fixed roles, global, each including the rights of the one before (spec 2026-11-22-2200, section 1). A user has
/// one role; a directory user in several mapped groups gets the highest.
/// </summary>
public static class AppRoles
{
    public const string ReadOnly = UserRoles.ReadOnly;

    public const string RestoreOperator = UserRoles.RestoreOperator;

    public const string Operator = UserRoles.Operator;

    public const string Administrator = UserRoles.Administrator;

    /// <summary>From the fewest rights to the most.</summary>
    public static IReadOnlyList<string> Ascending => UserRoles.Ascending;

    /// <summary>The role's place in <see cref="Ascending"/>; -1 for anything else.</summary>
    public static int Rank(string? role) => UserRoles.Rank(role);

    /// <summary>The user's role: the highest of the role claims (cookie and API tokens carry them alike).</summary>
    public static string? Of(ClaimsPrincipal user) => UserRoles.Highest(user.FindAll(ClaimTypes.Role).Select(c => c.Value));

    public static string Display(string? role) => UserRoles.Display(role);

    /// <summary>The roles at or above <paramref name="minimum"/>.</summary>
    public static string[] AtLeast(string minimum) => [.. Ascending.Skip(Rank(minimum))];
}

/// <summary>
/// The authorization policies. Every one of them refuses a metrics-only token (it reads <c>/metrics</c> and nothing else).
/// The fallback is <see cref="Administer"/>: an endpoint nobody gave a policy is for administrators only, never open.
/// </summary>
public static class Policies
{
    /// <summary>Any signed-in user, whatever the role: own tokens, own home screen, about, sign-out.</summary>
    public const string SignedIn = "SignedIn";

    public const string ReadOnly = "ReadOnly";

    public const string Restore = "Restore";

    public const string Operate = "Operate";

    public const string Administer = "Administer";

    /// <summary>Restore operator and above, or a SQL publisher on an object group (the endpoint checks the target).</summary>
    public const string SqlPublish = "SqlPublish";

    /// <summary>Read-only and above, or a SQL publisher on an object group: the SQL area (databases, own sessions, the publish dialog's lists).</summary>
    public const string SqlRead = "SqlRead";

    /// <summary>The role a policy needs at least; null for <see cref="SignedIn"/> and other policies.</summary>
    public static string? MinimumRole(string? policy) => policy switch
    {
        ReadOnly or SqlRead => AppRoles.ReadOnly,
        Restore or SqlPublish => AppRoles.RestoreOperator,
        Operate => AppRoles.Operator,
        Administer => AppRoles.Administrator,
        _ => null,
    };

    public static AuthorizationBuilder AddRolePolicies(this AuthorizationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var signedIn = Base().Build();
        builder.AddPolicy(SignedIn, signedIn);
        foreach (var policy in new[] { ReadOnly, Restore, Operate, Administer })
        {
            builder.AddPolicy(policy, Base().RequireRole(AppRoles.AtLeast(MinimumRole(policy)!)).Build());
        }

        builder.AddPolicy(SqlPublish, Base().AddRequirements(new ScopedRoleRequirement(UserRoles.SqlPublisher, AppRoles.RestoreOperator)).Build());
        builder.AddPolicy(SqlRead, Base().AddRequirements(new ScopedRoleRequirement(UserRoles.SqlPublisher, AppRoles.ReadOnly)).Build());
        var administer = Base().RequireRole(AppRoles.Administrator).Build();
        return builder.SetDefaultPolicy(administer).SetFallbackPolicy(administer);

        static AuthorizationPolicyBuilder Base() => new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(c => !c.User.IsMetricsToken());
    }
}
