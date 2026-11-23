namespace Backdafuckup.Contracts;

/// <summary>
/// The four fixed roles, each including the rights of the one before: Read-only, Restore operator, Operator,
/// Administrator. A user has one role.
/// </summary>
public static class UserRoles
{
    public const string ReadOnly = "ReadOnly";

    public const string RestoreOperator = "RestoreOperator";

    public const string Operator = "Operator";

    public const string Administrator = "Administrator";

    /// <summary>From the fewest rights to the most.</summary>
    public static IReadOnlyList<string> Ascending { get; } = [ReadOnly, RestoreOperator, Operator, Administrator];

    /// <summary>The role's place in <see cref="Ascending"/>; -1 for anything else.</summary>
    public static int Rank(string? role) => role switch
    {
        ReadOnly => 0,
        RestoreOperator => 1,
        Operator => 2,
        Administrator => 3,
        _ => -1,
    };

    /// <summary>The highest of these roles, or null when none is one of ours.</summary>
    public static string? Highest(IEnumerable<string> roles) => roles.Where(r => Rank(r) >= 0).OrderByDescending(Rank).FirstOrDefault();

    public static string Display(string? role) => role switch
    {
        ReadOnly => "Read-only",
        RestoreOperator => "Restore operator",
        Operator => "Operator",
        Administrator => "Administrator",
        null => "no role",
        _ => role,
    };
}

/// <summary>Where a user signs in: a local account, Active Directory, or an identity provider (OIDC).</summary>
public static class UserSources
{
    public const string Local = "local";

    public const string ActiveDirectory = "ad";

    public const string Oidc = "oidc";
}

/// <param name="Source">local, ad or oidc (<see cref="UserSources"/>).</param>
/// <param name="Role">The user's role (<see cref="UserRoles"/>), or null.</param>
/// <param name="Locked">Locked out: by an administrator, or for a while after failed sign-ins.</param>
/// <param name="IsYou">The signed-in user.</param>
public sealed record UserDto(Guid Id, string UserName, string? DisplayName, string Source, string? Role, DateTimeOffset? LastSignInUtc, bool Locked, bool IsYou);

/// <summary>A local user (password rules as at the setup: 12 characters at least).</summary>
public sealed record CreateUserDto(string UserName, string? DisplayName, string Password, string Role);

public sealed record SetUserRoleDto(string Role);

/// <summary>A new password for a local user, set by an administrator.</summary>
public sealed record ResetPasswordDto(string NewPassword);

/// <summary>The signed-in local user changes their own password.</summary>
public sealed record ChangePasswordDto(string CurrentPassword, string NewPassword);
