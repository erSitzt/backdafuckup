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

    /// <summary>Restore operator and above, or a SQL publisher, Restore operator or Operator on an object group (the endpoint checks the target).</summary>
    public const string SqlPublish = "SqlPublish";

    /// <summary>
    /// Read-only and above, or any role on an object group: the endpoint shows only what the groups hold (a SQL publisher
    /// sees the SQL area and its own sessions, a role such as Restore operator on a group that group's VMs and computers).
    /// </summary>
    public const string ScopedRead = "ScopedRead";

    /// <summary>Restore operator and above, or Restore operator or Operator on an object group (the endpoint checks the objects).</summary>
    public const string ScopedRestore = "ScopedRestore";

    /// <summary>Operator and above, or Operator on an object group (the endpoint checks the objects).</summary>
    public const string ScopedOperate = "ScopedOperate";

    /// <summary>The role a policy needs at least; null for <see cref="SignedIn"/> and other policies.</summary>
    public static string? MinimumRole(string? policy) => policy switch
    {
        ReadOnly or ScopedRead => AppRoles.ReadOnly,
        Restore or SqlPublish or ScopedRestore => AppRoles.RestoreOperator,
        Operate or ScopedOperate => AppRoles.Operator,
        Administer => AppRoles.Administrator,
        _ => null,
    };

    /// <summary>The roles on object groups that pass a scoped policy, or null for the others.</summary>
    public static IReadOnlyList<string>? ScopedRoles(string? policy) => policy switch
    {
        ScopedRead => [UserRoles.SqlPublisher, UserRoles.ReadOnly, UserRoles.RestoreOperator, UserRoles.Operator],
        SqlPublish => [UserRoles.SqlPublisher, UserRoles.RestoreOperator, UserRoles.Operator],
        ScopedRestore => [UserRoles.RestoreOperator, UserRoles.Operator],
        ScopedOperate => [UserRoles.Operator],
        _ => null,
    };

    /// <summary>" (or SQL publisher or Restore operator on an object group)" for the 403 of a scoped policy.</summary>
    public static string ScopedText(string? policy) => policy switch
    {
        ScopedRead => " (or a role on an object group)",
        SqlPublish => $" (or {AppRoles.Display(UserRoles.SqlPublisher)} or {AppRoles.Display(UserRoles.RestoreOperator)} on an object group)",
        ScopedRestore => $" (or {AppRoles.Display(UserRoles.RestoreOperator)} on an object group)",
        ScopedOperate => $" (or {AppRoles.Display(UserRoles.Operator)} on an object group)",
        _ => string.Empty,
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

        foreach (var policy in new[] { SqlPublish, ScopedRead, ScopedRestore, ScopedOperate })
        {
            builder.AddPolicy(policy, Base().AddRequirements(new ScopedRoleRequirement(ScopedRoles(policy)!, MinimumRole(policy)!)).Build());
        }

        var administer = Base().RequireRole(AppRoles.Administrator).Build();
        return builder.SetDefaultPolicy(administer).SetFallbackPolicy(administer);

        static AuthorizationPolicyBuilder Base() => new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(c => !c.User.IsMetricsToken());
    }
}
